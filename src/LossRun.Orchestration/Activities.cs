using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LossRun.Api.Contracts;
using LossRun.Contracts;
using LossRun.Data;
using LossRun.Formats;
using LossRun.Formats.Replay;
using LossRun.Ingestion;
using LossRun.Ingestion.ContentUnderstanding;
using LossRun.Ingestion.Metering;
using LossRun.Learning;
using LossRun.Rules;

namespace LossRun.Orchestration;

/// <summary>Everything the activities need; built once per host (Functions DI) or per test.</summary>
/// <param name="Embeddings">Per-upload embedding client (metered on the upload's meter); null disables the semantic tier.</param>
/// <param name="LearnModel">Per-upload learn/delta model client (metered on the upload's meter).</param>
/// <param name="Records">System of record (brief 09): SQL when configured, else the Blob layout of <paramref name="Store"/>.</param>
public sealed record LossRunRuntime(
    IObjectStore Store,
    IFormatRegistry Registry,
    IContentUnderstandingService ContentUnderstanding,
    IngestionOptions Ingestion,
    LearnOptions Learn,
    Func<ICostMeter, IEmbeddingService?> Embeddings,
    Func<ICostMeter, ILearnModel> LearnModel,
    IWebhookSender Webhooks,
    TimeProvider Clock,
    PriceTable? Prices = null,
    Glossary? Glossary = null,
    IRecordStore? Records = null,
    IChatIndexQueue? ChatIndex = null,
    IOutboxRelay? Outbox = null)
{
    private IRecordStore? _blobRecords;

    public IRecordStore RecordStore => Records ?? (_blobRecords ??= new BlobRecordStore(Store));

    public PriceTable PriceTable => Prices ?? PriceTable.Embedded;
    public Glossary GlossaryOrSeed => Glossary ?? CanonicalData.Glossary;

    /// <summary>
    /// Records a command or notification through the transactional outbox (brief 12b): the audit row and the outbox rows
    /// in one transaction, then a best-effort publish (the relay's timer sweep publishes anything this misses).
    /// </summary>
    public async Task SendAsync(AuditEvent audit, Actor actor, IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken = default)
    {
        await RecordStore.AuditWithOutboxAsync(audit, actor, messages, cancellationToken).ConfigureAwait(false);
        PublishSoon(messages);
    }

    /// <summary>
    /// Publishes committed outbox rows without making the caller wait (brief 12b load test): if this is lost with the process,
    /// the 30 s sweep publishes them. Never throws (OutboxRelay).
    /// </summary>
    public void PublishSoon(IReadOnlyList<OutboxMessage> messages)
    {
        if (Outbox is { } relay && messages.Count > 0)
        {
            IReadOnlyList<string> ids = [.. messages.Select(m => m.Id)];
            _ = Task.Run(() => relay.RelayAsync(ids, CancellationToken.None), CancellationToken.None);
        }
    }

    /// <summary>The <c>review.decided</c> CloudEvent of a decision (committed with it by <see cref="IRecordStore.TryApplyDecisionAsync"/>).</summary>
    public static OutboxMessage DecidedEvent(string? quoteId, string uploadId, DocumentResult after, ReviewDecision decision) =>
        OutboxMessage.Event(OutboxKinds.ReviewDecided, quoteId, $"documents/{decision.DocumentId}", new
        {
            decision.DocumentId, uploadId, quoteId, decision.Action, overrides = decision.Overrides.Count, revision = after.Revision, decision.User, decision.Role,
            decidedAt = decision.At,
        }, decision.User, decision.At);

    /// <summary>A notification with no audit row of its own (its cause is audited where it happened).</summary>
    public Task NotifyAsync(OutboxMessage message, CancellationToken cancellationToken = default) =>
        SendAsync(new AuditEvent(message.CreatedAt, Actor.System.UserId, Actor.System.Role, "", "", null), Actor.System, [message], cancellationToken);
}

/// <summary>Raw CU results go next to the upload's documents.</summary>
public sealed class StoreRawResultStore(IObjectStore store, string uploadId) : IRawResultStore
{
    public async Task<string> SaveAsync(string documentId, string name, string json, CancellationToken cancellationToken)
    {
        var path = StorePaths.Document(uploadId, documentId, name);
        await store.PutAsync(Containers.Extractions, path, BinaryData.FromString(json), true, cancellationToken).ConfigureAwait(false);
        return $"{Containers.Extractions}/{path}";
    }
}

/// <summary>The activity bodies (brief 07 §1). Each is idempotent: a retried activity rewrites the same blobs.</summary>
public sealed class UploadActivities(LossRunRuntime runtime)
{
    private IObjectStore Store => runtime.Store;

    private IRecordStore Records => runtime.RecordStore;

    // ------------------------------------------------------------------ intake

    public async Task<IReadOnlyList<FileWork>> ExpandUploadAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        var manifest = await UpdateManifestAsync(uploadId, m => m.Status = UploadStatuses.Processing, cancellationToken).ConfigureAwait(false);
        return manifest.Files.Select(f => new FileWork(uploadId, f.FileName)).ToList();
    }

    /// <summary>Sniff, unlock, expand archives, classify bundles, CU layout or native spreadsheet read (brief 04 pipeline) for one file.</summary>
    public async Task<ParseResult> ParseFileAsync(FileWork file, CancellationToken cancellationToken = default)
    {
        var bytes = (await Store.GetAsync(Containers.Uploads, StorePaths.Source(file.UploadId, file.FileName), cancellationToken).ConfigureAwait(false))?.ToArray()
            ?? throw new InvalidOperationException($"Source {file.FileName} of {file.UploadId} is missing.");
        var pipeline = new IngestionPipeline(runtime.ContentUnderstanding, new UploadCostMeter(Records, file.UploadId), new StoreRawResultStore(Store, file.UploadId),
            runtime.PriceTable, runtime.GlossaryOrSeed, runtime.Ingestion with { DocumentIdScope = file.UploadId });
        var result = await pipeline.IngestAsync(file.FileName, bytes, cancellationToken).ConfigureAwait(false);

        var items = new List<ManifestItem>();
        var lossRuns = new List<DocumentWork>();
        foreach (var graph in result.Documents)
        {
            await Store.PutJsonAsync(Containers.Extractions, StorePaths.Document(file.UploadId, graph.DocumentId, "graph.json"), graph, cancellationToken).ConfigureAwait(false);
            await Records.IndexDocumentAsync(graph.DocumentId, file.UploadId, cancellationToken).ConfigureAwait(false);
            var range = graph.SourceFile.FirstPage is { } first ? $"{first}-{graph.SourceFile.LastPage}" : null;
            if (graph.Segments.Count == 0 || graph.SourceFile.FirstPage is not null)
            {
                items.Add(new ManifestItem
                {
                    DocumentId = graph.DocumentId, FileName = file.FileName, ParentDocumentId = graph.SourceFile.ParentDocumentId, PageRange = range,
                    Classification = "LossRun", Status = ItemStatuses.Processing, BlobPath = StorePaths.Document(file.UploadId, graph.DocumentId, "graph.json"),
                });
                lossRuns.Add(new DocumentWork(file.UploadId, graph.DocumentId, file.FileName, graph.SourceFile.Kind == FileKind.Pdf));
                continue;
            }

            // A classified bundle: its other segments are kept, not processed (ADR 0005).
            foreach (var segment in graph.Segments.Where(s => s.ChildDocumentId is null))
            {
                // Indexed too: chat cites kept segments, and their pages resolve through this upload (brief 12).
                await Records.IndexDocumentAsync($"{graph.DocumentId}-p{segment.StartPage}-{segment.EndPage}", file.UploadId, cancellationToken).ConfigureAwait(false);
                items.Add(new ManifestItem
                {
                    DocumentId = $"{graph.DocumentId}-p{segment.StartPage}-{segment.EndPage}", FileName = file.FileName, ParentDocumentId = graph.DocumentId,
                    PageRange = $"{segment.StartPage}-{segment.EndPage}", Classification = segment.Category, Status = ItemStatuses.KeptNotProcessed,
                    Reason = segment.DerivedDecision ?? $"classified as {segment.Category} (confidence {segment.Confidence?.ToString("0.00", CultureInfo.InvariantCulture) ?? "n/a"}); kept, not extracted",
                    BlobPath = $"{Containers.Uploads}/{StorePaths.Source(file.UploadId, file.FileName)}",
                });
            }
        }

        items.AddRange(result.Unsupported.Select(u => new ManifestItem
        {
            DocumentId = "unsupported-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{file.UploadId}/{u.FileName}")))[..12],
            FileName = u.FileName, Classification = u.Kind.ToString(), Status = ItemStatuses.Unsupported, Reason = u.Reason,
            BlobPath = $"{Containers.Uploads}/{StorePaths.Source(file.UploadId, file.FileName)}",
        }));
        if (items.Any(i => i.Status == ItemStatuses.KeptNotProcessed) && runtime.ChatIndex is { } index)
        {
            await index.EnqueueAsync(file.UploadId, cancellationToken).ConfigureAwait(false); // kept items are searchable at once
        }

        return new ParseResult(items, lossRuns);
    }

    public Task RecordItemsAsync(ItemsInput input, CancellationToken cancellationToken = default) =>
        UpdateManifestAsync(input.UploadId, m =>
        {
            foreach (var item in input.Items)
            {
                m.Items.RemoveAll(i => i.DocumentId == item.DocumentId);
                m.Items.Add(item);
            }
        }, cancellationToken);

    // ------------------------------------------------------------------ format memory

    public async Task<RouteResult> RouteAsync(DocumentWork work, CancellationToken cancellationToken = default)
    {
        var (graph, submission, meter) = await LoadAsync(work, cancellationToken).ConfigureAwait(false);
        var memory = new FormatMemory(runtime.Registry, runtime.Embeddings(meter));
        var (match, replay, decision) = await memory.ProcessAsync(graph, work.UploadId, runtime.Clock.GetUtcNow(), null, submission, cancellationToken).ConfigureAwait(false);
        await Store.PutJsonAsync(Containers.Extractions, StorePaths.Document(work.UploadId, work.DocumentId, "routing.json"), decision, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            await SaveReplayAsync(work, replay, cancellationToken).ConfigureAwait(false);
        }

        return new RouteResult(work.DocumentId, decision.Tier.ToString(), match.Format?.Ref, match.Drift, replay?.UnmappedHeaders ?? [], decision.Reasons, decision.Badge,
            replay is not null, await CostSoFarAsync(work, cancellationToken).ConfigureAwait(false));
    }

    public async Task<LearnResult> DeltaAsync(LearnInput input, CancellationToken cancellationToken = default)
    {
        var (graph, submission, meter) = await LoadAsync(input.Work, cancellationToken).ConfigureAwait(false);
        var spec = await GetSpecAsync(input.Route.FormatRef!, cancellationToken).ConfigureAwait(false);
        var (learner, repairer) = Learners(meter);
        var outcome = await repairer.RepairAsync(graph, spec, input.Route.Unmapped, input.Work.UploadId, submission, null, cancellationToken).ConfigureAwait(false);
        _ = learner;
        return await LearnResultAsync(input.Work, outcome, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LearnResult> LearnAsync(LearnInput input, CancellationToken cancellationToken = default)
    {
        var (graph, submission, meter) = await LoadAsync(input.Work, cancellationToken).ConfigureAwait(false);
        var prior = input.Route.FormatRef is { } formatRef && input.Route.Drift ? await GetSpecAsync(formatRef, cancellationToken).ConfigureAwait(false) : null;
        var pdf = runtime.Learn.IncludePageImage && input.Work.IsPdf
            ? (await Store.GetAsync(Containers.Uploads, StorePaths.Source(input.Work.UploadId, input.Work.FileName), cancellationToken).ConfigureAwait(false))?.ToArray()
            : null;
        var (learner, _) = Learners(meter);
        var outcome = await learner.LearnAsync(new LearnRequest(graph, input.Work.UploadId, submission, prior, string.Join("; ", input.Route.Reasons), pdf),
            cancellationToken).ConfigureAwait(false);
        return await LearnResultAsync(input.Work, outcome, cancellationToken).ConfigureAwait(false);
    }

    private async Task<LearnResult> LearnResultAsync(DocumentWork work, LearnOutcome outcome, CancellationToken cancellationToken)
    {
        // The published spec's replay becomes the document's result; an unpublished best attempt is kept for the reviewer.
        if (outcome.Verification?.Replay is { } replay)
        {
            var name = outcome.Published ? "replay.json" : "best-attempt.replay.json";
            await Store.PutAsync(Containers.Extractions, StorePaths.Document(work.UploadId, work.DocumentId, name), BinaryData.FromString(replay.ToJson()), true,
                cancellationToken).ConfigureAwait(false);
        }

        return new LearnResult(work.DocumentId, outcome.Published, outcome.Published ? outcome.Spec!.Ref : null, outcome.Published ? outcome.Spec!.Status : null,
            outcome.Reasons, outcome.ModelCalls, await CostSoFarAsync(work, cancellationToken).ConfigureAwait(false));
    }

    // ------------------------------------------------------------------ validate, persist, review

    public async Task<DocumentOutcome> ValidateAndPersistAsync(PersistInput input, CancellationToken cancellationToken = default)
    {
        var work = input.Work;
        var replay = await GetReplayAsync(work, "replay.json", cancellationToken).ConfigureAwait(false)
            ?? await GetReplayAsync(work, "best-attempt.replay.json", cancellationToken).ConfigureAwait(false);
        var routing = await Store.GetJsonAsync<RoutingDecision>(Containers.Extractions, StorePaths.Document(work.UploadId, work.DocumentId, "routing.json"), cancellationToken)
            .ConfigureAwait(false);

        var learned = input.Learn;
        var finalTier = learned is null ? input.Route.Tier
            : learned.Published ? (input.Route.Tier == "ReplayWithDelta" ? "Delta" : "Learned")
            : "Review";
        var reviewKind = finalTier == "Review" ? ReviewKinds.DocumentReview
            : routing?.ConfirmNewFormat == true || learned?.FormatStatus == FormatLifecycle.Shadow ? ReviewKinds.ConfirmFormat
            : null;

        // Validators run on every document, replay hits included (CLAUDE.md).
        var document = replay?.Document ?? new LossRunDocument { DocumentId = work.DocumentId };
        var outcomes = RuleEvaluator.Default.Evaluate(document).Outcomes.ToList();
        var events = (await Records.ReadUsageAsync(work.UploadId, cancellationToken).ConfigureAwait(false)).Where(e => e.DocumentId == work.DocumentId).ToList();
        var cost = CostCalculator.Compute(work.DocumentId, work.UploadId, finalTier, events, runtime.PriceTable);
        var formatRef = learned?.FormatRef ?? (finalTier == "Review" ? null : input.Route.FormatRef);

        var result = new DocumentResult
        {
            DocumentId = work.DocumentId, UploadId = work.UploadId, Document = document, RuleOutcomes = outcomes, Routing = routing, FormatRef = formatRef, Cost = cost,
            ReviewState = reviewKind is null ? null : "pending",
        };
        await Records.SaveResultAsync(result, Actor.System, cancellationToken).ConfigureAwait(false);

        var now = runtime.Clock.GetUtcNow();
        if (learned is { Published: true, FormatRef: { } learnedRef })
        {
            var quote = (await GetManifestAsync(work.UploadId, cancellationToken).ConfigureAwait(false)).Submission.QuoteId;
            await runtime.NotifyAsync(OutboxMessage.Event(OutboxKinds.FormatLearned, quote, $"formats/{learnedRef}",
                new { formatRef = learnedRef, status = learned.FormatStatus, documentId = work.DocumentId, work.UploadId, quoteId = quote, tier = finalTier }, Actor.System.UserId, now),
                cancellationToken).ConfigureAwait(false);
        }
        if (reviewKind is not null)
        {
            var reasons = learned is { Published: false } ? [.. learned.Reasons] : routing?.Reasons.ToList() ?? [];
            await Records.OpenReviewAsync(new ReviewItem
            {
                DocumentId = work.DocumentId, UploadId = work.UploadId, Kind = reviewKind, State = "pending", Reasons = reasons, Badge = routing?.Badge, FormatRef = formatRef,
                OpenedAt = now,
            }, cancellationToken).ConfigureAwait(false);
        }

        var claims = document.PolicyPeriods.Sum(p => p.Claims.Count);
        await UpdateManifestAsync(work.UploadId, m =>
        {
            var item = m.Items.FirstOrDefault(i => i.DocumentId == work.DocumentId);
            if (item is null)
            {
                return;
            }

            item.Status = reviewKind == ReviewKinds.DocumentReview ? ItemStatuses.AwaitingReview : ItemStatuses.Processed;
            item.RoutingTier = finalTier;
            item.Badge = routing?.Badge;
            item.FormatRef = formatRef;
            item.FormatStatus = learned?.FormatStatus ?? routing?.FormatStatus;
            item.ClaimCount = claims;
            item.CostUsd = cost.CostUsd;
            item.ReviewKind = reviewKind;
            item.Reason = finalTier == "Review" ? string.Join("; ", learned?.Reasons ?? routing?.Reasons ?? []) : item.Reason;
            if (claims > 0 && reviewKind != ReviewKinds.DocumentReview && m.FirstClaimMs is null)
            {
                m.FirstClaimMs = (long)(now - m.CreatedAt).TotalMilliseconds;
            }
        }, cancellationToken).ConfigureAwait(false);

        if (runtime.ChatIndex is { } index)
        {
            await index.EnqueueAsync(work.UploadId, cancellationToken).ConfigureAwait(false);
        }

        return new DocumentOutcome(work.DocumentId, finalTier, reviewKind, claims, cost.CostUsd);
    }

    public async Task<UploadCompletion> CompleteUploadAsync(CompleteInput input, CancellationToken cancellationToken = default)
    {
        var events = await Records.ReadUsageAsync(input.UploadId, cancellationToken).ConfigureAwait(false);
        var byDocument = events.GroupBy(e => e.DocumentId).ToDictionary(g => g.Key, g => CostCalculator.Compute(g.Key, input.UploadId, "upload", g, runtime.PriceTable));
        var cost = new UploadCost(byDocument.Values.Sum(c => c.CostUsd), byDocument.Values.Sum(c => c.LlmCalls), byDocument.Values.Sum(c => c.EmbeddingCalls),
            byDocument.Values.Sum(c => c.Pages), byDocument.ToDictionary(p => p.Key, p => p.Value.CostUsd));
        var awaiting = input.Outcomes.Count(o => o.ReviewKind == ReviewKinds.DocumentReview);
        var now = runtime.Clock.GetUtcNow();
        var manifest = await UpdateManifestAsync(input.UploadId, m =>
        {
            m.Cost = cost;
            m.Status = awaiting > 0 ? UploadStatuses.AwaitingReview : UploadStatuses.Completed;
            m.CompletedAt = now;
            m.CompletedMs = (long)(now - m.CreatedAt).TotalMilliseconds;
            foreach (var item in m.Items.Where(i => i.Status == ItemStatuses.Processing))
            {
                item.Status = ItemStatuses.Processed;
            }
        }, cancellationToken).ConfigureAwait(false);

        var envelope = new WebhookEnvelope("upload.completed", input.UploadId, now, manifest.Status, input.Outcomes.Count, awaiting, cost.TotalUsd);
        await runtime.Webhooks.SendAsync(envelope, cancellationToken).ConfigureAwait(false);

        // Brief 12b: the CloudEvent for subscribers, and (for a quote) the analysis summary pushed to the quote record.
        // The full quote payload v2 stays behind its URL (claim check: a 1,000-claim payload exceeds a 256 KB message).
        var quoteId = manifest.Submission.QuoteId;
        var summary = new
        {
            quoteId, input.UploadId, manifest.Status, documents = input.Outcomes.Count, awaitingReview = awaiting, claims = input.Outcomes.Sum(o => o.ClaimCount),
            costUsd = cost.TotalUsd, completedAt = now, quotePayloadUrl = quoteId is null ? null : $"/api/v1/quotes/{Uri.EscapeDataString(quoteId)}/quote-payload",
        };
        var messages = new List<OutboxMessage> { OutboxMessage.Event(OutboxKinds.UploadCompleted, quoteId, $"uploads/{input.UploadId}", summary, Actor.System.UserId, now) };
        if (quoteId is not null)
        {
            messages.Add(OutboxMessage.Command(OutboxKinds.QuotePayload, quoteId, summary, Actor.System.UserId, now, $"uploads/{input.UploadId}"));
        }

        await runtime.SendAsync(new AuditEvent(now, Actor.System.UserId, Actor.System.Role, quoteId is null ? "" : "quote.payload.pushed", input.UploadId, null,
            quoteId is null ? null : QuoteAudit.FieldPath(quoteId), Rationale: $"upload {input.UploadId} {manifest.Status}: analysis summary to the quote system"),
            Actor.System, messages, cancellationToken).ConfigureAwait(false);
        if (runtime.ChatIndex is { } index)
        {
            await index.EnqueueAsync(input.UploadId, cancellationToken).ConfigureAwait(false);
        }
        return new UploadCompletion(input.UploadId, manifest.Status, cost.TotalUsd, awaiting);
    }

    /// <summary>Applies a reviewer decision: overrides (lineage extractor <c>manual</c>), re-derived values, re-validation, format approval,
    /// computed by <see cref="DocumentEdits"/> and persisted in one unit by the record store (SQL: <see cref="ClaimCommandService"/>).</summary>
    public async Task<DocumentOutcome> ApplyDecisionAsync(ReviewDecision decision, CancellationToken cancellationToken = default)
    {
        var uploadId = await Records.UploadOfDocumentAsync(decision.DocumentId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Document {decision.DocumentId} is unknown.");
        var before = await Records.GetResultAsync(decision.DocumentId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Result of {decision.DocumentId} is missing.");
        var (after, changes) = DocumentEdits.Apply(before, decision);

        var pending = await Records.GetReviewAsync(decision.DocumentId, cancellationToken).ConfigureAwait(false);
        var approve = (decision.PromoteToFormat || pending?.Kind == ReviewKinds.ConfirmFormat && decision.Action != ReviewActions.Reject) && after.FormatRef is not null;
        if (approve)
        {
            var (formatId, version) = SplitRef(after.FormatRef!);
            await FormatLifecycle.ApproveAsync(runtime.Registry, formatId, version, decision.User, decision.At, cancellationToken).ConfigureAwait(false);
        }

        await Records.ApplyDecisionAsync(new DecisionRecord(uploadId, before, after, decision, changes, approve), cancellationToken).ConfigureAwait(false);

        var hardFailures = after.RuleOutcomes.Count(o => o.Status == RuleStatus.Fail && o.Severity == RuleSeverity.Hard);
        await UpdateManifestAsync(uploadId, m =>
        {
            if (m.Items.FirstOrDefault(i => i.DocumentId == decision.DocumentId) is { } item)
            {
                item.Status = decision.Action == ReviewActions.Reject ? ItemStatuses.Rejected : ItemStatuses.Processed;
                item.Reason = $"{decision.Action} by {decision.User}: {decision.Rationale}; {hardFailures} hard failure(s) after re-validation";
            }

            if (!m.Items.Any(i => i.Status == ItemStatuses.AwaitingReview))
            {
                m.Status = UploadStatuses.Completed;
            }
        }, cancellationToken).ConfigureAwait(false);

        await NotifyDecidedAsync(runtime, uploadId, after, decision, cancellationToken).ConfigureAwait(false);
        return new DocumentOutcome(decision.DocumentId, decision.Action, null, after.Document.PolicyPeriods.Sum(p => p.Claims.Count), after.Cost?.CostUsd ?? 0);
    }

    /// <summary>The <c>review.decided</c> CloudEvent (orchestrated decisions, reopened reviews and direct overrides).</summary>
    /// <param name="knownQuoteId">The quote when the caller already has it ("" for none); null looks it up from the manifest.</param>
    internal static async Task NotifyDecidedAsync(LossRunRuntime runtime, string uploadId, DocumentResult after, ReviewDecision decision, CancellationToken cancellationToken,
        string? knownQuoteId = null)
    {
        var quoteId = knownQuoteId is not null ? (knownQuoteId.Length == 0 ? null : knownQuoteId)
            : (await runtime.RecordStore.GetManifestAsync(uploadId, cancellationToken).ConfigureAwait(false))?.Submission.QuoteId;
        await runtime.NotifyAsync(OutboxMessage.Event(OutboxKinds.ReviewDecided, quoteId, $"documents/{decision.DocumentId}", new
        {
            decision.DocumentId, uploadId, quoteId, decision.Action, overrides = decision.Overrides.Count, revision = after.Revision, decision.User, decision.Role,
            decidedAt = decision.At,
        }, decision.User, decision.At), cancellationToken).ConfigureAwait(false);
    }

    public async Task ExpireReviewsAsync(ExpireInput input, CancellationToken cancellationToken = default)
    {
        var now = runtime.Clock.GetUtcNow();
        foreach (var documentId in input.DocumentIds)
        {
            await Records.ExpireReviewAsync(input.UploadId, documentId, now, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ helpers

    private (FormatLearner Learner, FormatRepairer Repairer) Learners(ICostMeter meter)
    {
        var model = runtime.LearnModel(meter);
        var learner = new FormatLearner(model, runtime.Registry, runtime.Learn, runtime.Embeddings(meter), runtime.Clock);
        return (learner, new FormatRepairer(model, learner, runtime.Learn));
    }

    private async Task<(DocumentGraph Graph, SubmissionContext Submission, ICostMeter Meter)> LoadAsync(DocumentWork work, CancellationToken cancellationToken)
    {
        var graph = await Store.GetJsonAsync<DocumentGraph>(Containers.Extractions, StorePaths.Document(work.UploadId, work.DocumentId, "graph.json"), cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidOperationException($"Graph {work.DocumentId} is missing.");
        var manifest = await GetManifestAsync(work.UploadId, cancellationToken).ConfigureAwait(false);
        return (graph, manifest.Submission.ToContext(), new UploadCostMeter(Records, work.UploadId));
    }

    private async Task<UploadManifest> GetManifestAsync(string uploadId, CancellationToken cancellationToken) =>
        await Records.GetManifestAsync(uploadId, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"Manifest of {uploadId} is missing.");

    private Task<UploadManifest> UpdateManifestAsync(string uploadId, Action<UploadManifest> change, CancellationToken cancellationToken) =>
        Records.UpdateManifestAsync(uploadId, m =>
        {
            var manifest = m ?? throw new InvalidOperationException($"Manifest of {uploadId} is missing.");
            change(manifest);
            return manifest;
        }, Actor.System, cancellationToken);

    private Task SaveReplayAsync(DocumentWork work, ReplayResult replay, CancellationToken cancellationToken) =>
        Store.PutAsync(Containers.Extractions, StorePaths.Document(work.UploadId, work.DocumentId, "replay.json"), BinaryData.FromString(replay.ToJson()), true, cancellationToken);

    private Task<ReplayResult?> GetReplayAsync(DocumentWork work, string name, CancellationToken cancellationToken) =>
        Store.GetJsonAsync<ReplayResult>(Containers.Extractions, StorePaths.Document(work.UploadId, work.DocumentId, name), cancellationToken);

    private async Task<decimal> CostSoFarAsync(DocumentWork work, CancellationToken cancellationToken)
    {
        var events = (await Records.ReadUsageAsync(work.UploadId, cancellationToken).ConfigureAwait(false)).Where(e => e.DocumentId == work.DocumentId).ToList();
        return events.Count == 0 ? 0 : CostCalculator.Compute(work.DocumentId, work.UploadId, "so-far", events, runtime.PriceTable).CostUsd;
    }

    private async Task<CarrierFormat> GetSpecAsync(string formatRef, CancellationToken cancellationToken)
    {
        var (formatId, version) = SplitRef(formatRef);
        return await runtime.Registry.GetAsync(formatId, version, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Format {formatRef} is missing from the registry.");
    }

    internal static (string FormatId, int Version) SplitRef(string formatRef)
    {
        var at = formatRef.LastIndexOf('@');
        return (formatRef[..at], int.Parse(formatRef[(at + 1)..], CultureInfo.InvariantCulture));
    }

}

public interface IWebhookSender
{
    Task SendAsync(WebhookEnvelope envelope, CancellationToken cancellationToken = default);
}

/// <summary>Outbound <c>upload.completed</c> with an HMAC-SHA256 signature over the raw body (Service Bus / Event Grid is brief 11).</summary>
public sealed class HmacWebhookSender(Uri? url, string? secret, HttpClient? http = null) : IWebhookSender
{
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

    public const string SignatureHeader = "X-LossRun-Signature";
    public const string EventHeader = "X-LossRun-Event";

    public static string Sign(string secret, byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    public async Task SendAsync(WebhookEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (url is null || string.IsNullOrEmpty(secret))
        {
            return;
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(envelope, CanonicalJson.Options);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add(SignatureHeader, Sign(secret, body));
        request.Headers.Add(EventHeader, envelope.Event);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // best effort in the POC; delivery guarantees (outbox, retries) are brief 11
        }
    }
}
