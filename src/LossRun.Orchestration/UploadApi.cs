using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LossRun.Api.Contracts;
using LossRun.Contracts;
using LossRun.Data;
using LossRun.Formats;
using LossRun.Rules;

namespace LossRun.Orchestration;

/// <summary>What the API needs from Durable Functions (adapted from DurableTaskClient in LossRun.Functions; faked in tests).</summary>
public interface IOrchestrationClient
{
    /// <summary>Starts the upload orchestration with the upload id as instance id; false when it already exists.</summary>
    Task<bool> StartAsync(UploadInput input, CancellationToken cancellationToken = default);

    /// <summary>(runtime status, custom status JSON) or null when the instance does not exist.</summary>
    Task<(string RuntimeStatus, string? CustomStatus)?> GetAsync(string instanceId, CancellationToken cancellationToken = default);

    Task RaiseAsync(string instanceId, string eventName, object payload, CancellationToken cancellationToken = default);
}

/// <summary>An API outcome the HTTP layer turns into a response (JSON body, or bytes with a content type).</summary>
/// <param name="Headers">Extra response headers (e.g. <c>X-Feature-Snapshot: hit|miss</c>, which the load test splits on).</param>
public sealed record ApiResult(int Status, object? Body = null, byte[]? Bytes = null, string? ContentType = null, IReadOnlyDictionary<string, string>? Headers = null)
{
    public static ApiResult Ok(object body) => new(200, body);
    public static ApiResult Error(int status, string code, string message) => new(status, new ApiError(code, message));
}

public sealed record UploadFile(string FileName, byte[] Bytes);

public sealed record ApiOptions(string BaseUrl = "/api/v1", TimeSpan? ReviewTimeout = null)
{
    public TimeSpan ReviewTimeoutOrDefault => ReviewTimeout ?? TimeSpan.FromDays(7);
}

/// <summary>The HTTP API v1 behaviour (brief 07 §2), independent of the Functions host.</summary>
public sealed class UploadApi(LossRunRuntime runtime, IOrchestrationClient orchestrations, ApiOptions? options = null)
{
    private readonly ApiOptions _options = options ?? new ApiOptions();

    /// <summary>Custom status as the Durable data converter wrote it (property casing is the converter's, so match case-insensitively).</summary>
    private static readonly JsonSerializerOptions StatusJson = new(CanonicalJson.Options) { PropertyNameCaseInsensitive = true };
    private IObjectStore Store => runtime.Store;

    private IRecordStore Records => runtime.RecordStore;

    // ------------------------------------------------------------------ uploads

    /// <summary>
    /// Stores the files, writes the manifest and starts the orchestration. Idempotent per caller: the upload id derives from
    /// the caller and the <c>Idempotency-Key</c> header when given, else from the caller and the content (file names +
    /// SHA-256), so a re-POST returns the existing upload (<c>existing: true</c>) and two callers never share one.
    /// </summary>
    public async Task<ApiResult> CreateUploadAsync(Caller caller, IReadOnlyList<UploadFile> files, string? quoteId, string? carrierHint, string? idempotencyKey,
        CancellationToken cancellationToken = default, DateOnly? valuationDate = null, IReadOnlyList<ContextPeriod>? policyPeriods = null,
        IReadOnlyList<PeriodExposure>? payrollByPeriod = null, IReadOnlyList<PeriodExposure>? fteByPeriod = null, DateOnly? lastDayWorked = null,
        string? workspaceId = null)
    {
        if (files.Count == 0)
        {
            return ApiResult.Error(400, "no-files", "Attach at least one file (multipart field 'file').");
        }

        if (workspaceId is not null)
        {
            // Brief 12: a workspace upload belongs to its owner's private chat scope, never to a quote.
            if (quoteId is { Length: > 0 })
            {
                return ApiResult.Error(400, "workspace-and-quote", "An upload goes to a quote or to a workspace, not both.");
            }

            var workspace = await Records.GetWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            if (workspace is null || workspace.OwnerUserId != caller.UserId)
            {
                return ApiResult.Error(404, "not-found", $"Workspace '{workspaceId}' not found.");
            }

            if (workspace.DeletedAt is not null || workspace.ExpiresAt <= runtime.Clock.GetUtcNow())
            {
                return ApiResult.Error(410, "expired", $"Workspace '{workspaceId}' has expired or was deleted.");
            }
        }

        var hashes = files.Select(f => (f.FileName, Sha: Convert.ToHexStringLower(SHA256.HashData(f.Bytes)))).ToList();
        var key = idempotencyKey is { Length: > 0 } k ? $"key:{caller.UserId}:{k}" : $"content:{caller.UserId}:" + string.Join("|", hashes.Select(h => $"{h.FileName}:{h.Sha}").Order(StringComparer.Ordinal));
        var keyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var uploadId = "up-" + keyHash[..20];

        var existing = await Records.GetManifestAsync(uploadId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            foreach (var file in files)
            {
                await Store.PutAsync(Containers.Uploads, StorePaths.Source(uploadId, file.FileName), BinaryData.FromBytes(file.Bytes), overwrite: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            var submission = new SubmissionInfo(quoteId, carrierHint, caller.Role, caller.UserId, valuationDate, policyPeriods, payrollByPeriod, fteByPeriod, lastDayWorked,
                workspaceId);
            await Records.UpdateManifestAsync(uploadId, m => m ?? new UploadManifest
            {
                UploadId = uploadId,
                CreatedAt = runtime.Clock.GetUtcNow(),
                Status = UploadStatuses.Received,
                Submission = submission,
                Files = [.. files.Zip(hashes, (f, h) => new ManifestFile(f.FileName, h.Sha, f.Bytes.LongLength, $"{Containers.Uploads}/{StorePaths.Source(uploadId, f.FileName)}"))],
            }, new Actor(caller.UserId, caller.Role, "api"), cancellationToken).ConfigureAwait(false);
            await Store.PutJsonAsync(Containers.Extractions, StorePaths.KeyIndex(keyHash), new DocumentIndexEntry(uploadId), cancellationToken).ConfigureAwait(false);
            if (quoteId is { Length: > 0 })
            {
                await WorkbenchApi.MergeSubmissionAsync(Records, quoteId, submission, new Actor(caller.UserId, caller.Role, "api"), runtime.Clock.GetUtcNow(), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var started = await orchestrations.StartAsync(new UploadInput(uploadId, _options.ReviewTimeoutOrDefault), cancellationToken).ConfigureAwait(false);
        return new ApiResult(202, new UploadAccepted(uploadId, $"{_options.BaseUrl}/uploads/{uploadId}", $"{_options.BaseUrl}/uploads/{uploadId}/events",
            Existing: existing is not null || !started));
    }

    public async Task<ApiResult> GetUploadAsync(Caller caller, string uploadId, CancellationToken cancellationToken = default)
    {
        var manifest = await ManifestFor(caller, uploadId, cancellationToken).ConfigureAwait(false);
        return manifest is null ? NotFound("upload", uploadId) : ApiResult.Ok(manifest);
    }

    /// <summary>The upload's and each loss-run document's latest custom status (polling fallback and SSE payload).</summary>
    public async Task<ApiResult> GetStatusAsync(Caller caller, string uploadId, CancellationToken cancellationToken = default)
    {
        var manifest = await ManifestFor(caller, uploadId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return NotFound("upload", uploadId);
        }

        return ApiResult.Ok(await StatusViewAsync(manifest, cancellationToken).ConfigureAwait(false));
    }

    public async Task<UploadStatusView> StatusViewAsync(UploadManifest manifest, CancellationToken cancellationToken = default)
    {
        static UploadProgress? Parse(string? json) => json is null ? null : JsonSerializer.Deserialize<UploadProgress>(json, StatusJson);
        var parent = await orchestrations.GetAsync(manifest.UploadId, cancellationToken).ConfigureAwait(false);
        var documents = new List<UploadProgress>();
        foreach (var item in manifest.Items.Where(i => i.Classification == "LossRun"))
        {
            var child = await orchestrations.GetAsync(OrchestratorNames.DocumentInstance(manifest.UploadId, item.DocumentId), cancellationToken).ConfigureAwait(false);
            if (Parse(child?.CustomStatus) is { } progress)
            {
                documents.Add(progress);
            }
        }

        return new UploadStatusView(manifest.UploadId, parent?.RuntimeStatus ?? "Unknown", Parse(parent?.CustomStatus), documents);
    }

    // ------------------------------------------------------------------ documents

    public async Task<ApiResult> GetDocumentAsync(Caller caller, string documentId, CancellationToken cancellationToken = default)
    {
        var (result, error) = await ResultFor(caller, documentId, cancellationToken).ConfigureAwait(false);
        return error ?? ApiResult.Ok(result!);
    }

    /// <summary>
    /// The graph slice of one page (paragraphs, tables, cells, words with polygons) for highlight overlays. A spreadsheet's
    /// "page" is a sheet: its cells carry A1 addresses, and <c>sheets</c> lists the workbook's sheets so the UI renders the
    /// grid and pages by sheet name (brief 13: spreadsheets asked for page images and got 409).
    /// </summary>
    public async Task<ApiResult> GetLayoutAsync(Caller caller, string documentId, int page, CancellationToken cancellationToken = default)
    {
        var (graph, error) = await GraphFor(caller, documentId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var tableIds = graph!.Tables.Where(t => t.Page == page).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return ApiResult.Ok(new
        {
            documentId, page, graph.Unit,
            pageInfo = graph.Pages.FirstOrDefault(p => p.Number == page),
            sheets = graph.SourceFile.Kind == FileKind.Pdf ? null : graph.Pages.Select(p => new { p.Number, p.SheetName }).ToList(),
            paragraphs = graph.Paragraphs.Where(p => p.Page == page),
            tables = graph.Tables.Where(t => t.Page == page),
            cells = graph.Cells.Where(c => c.Page == page && (c.TableId is null || tableIds.Contains(c.TableId))),
            words = graph.Words.Where(w => w.Page == page),
        });
    }

    /// <summary>Page image rendered server-side from the original PDF (1-based page number within the document).</summary>
    public async Task<ApiResult> GetPageImageAsync(Caller caller, string documentId, int page, CancellationToken cancellationToken = default)
    {
        var (graph, error) = await GraphFor(caller, documentId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        if (graph!.SourceFile.Kind != FileKind.Pdf)
        {
            return ApiResult.Error(409, "not-a-pdf", "Page images exist for PDF documents only; spreadsheets carry sheet+cell lineage.");
        }

        var uploadId = (await Records.UploadOfDocumentAsync(documentId, cancellationToken).ConfigureAwait(false))!;
        var manifest = (await Records.GetManifestAsync(uploadId, cancellationToken).ConfigureAwait(false))!;
        var fileName = manifest.Items.First(i => i.DocumentId == documentId).FileName;
        var pdf = (await Store.GetAsync(Containers.Uploads, StorePaths.Source(uploadId, fileName), cancellationToken).ConfigureAwait(false))!.ToArray();
        var absolute = (graph.SourceFile.FirstPage ?? 1) + page - 1;
        try
        {
            using var bitmap = PDFtoImage.Conversion.ToImage(pdf, page: absolute - 1, options: new PDFtoImage.RenderOptions(Dpi: 110));
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return new ApiResult(200, Bytes: png.ToArray(), ContentType: "image/png");
        }
        catch (ArgumentOutOfRangeException)
        {
            return ApiResult.Error(404, "no-such-page", $"Document {documentId} has no page {page}.");
        }
    }

    public async Task<ApiResult> GetQuotePayloadAsync(Caller caller, string documentId, CancellationToken cancellationToken = default)
    {
        var (result, error) = await ResultFor(caller, documentId, cancellationToken).ConfigureAwait(false);
        return error ?? ApiResult.Ok(QuotePayloads.From(result!));
    }

    // ------------------------------------------------------------------ reviews

    public async Task<ApiResult> ListReviewsAsync(Caller caller, string state, CancellationToken cancellationToken = default)
    {
        if (!caller.IsReviewer)
        {
            return ApiResult.Error(403, "forbidden", "Reviews are for Underwriter, UWManager and Admin roles.");
        }

        return ApiResult.Ok((await Records.ListReviewsAsync(state, cancellationToken).ConfigureAwait(false)).ToList());
    }

    /// <summary>Records the decision and raises <c>ReviewDecision</c> on the upload orchestration (which applies, audits and re-validates).</summary>
    public async Task<ApiResult> DecideAsync(Caller caller, string documentId, ReviewDecisionRequest request, CancellationToken cancellationToken = default)
    {
        if (!caller.IsReviewer)
        {
            return ApiResult.Error(403, "forbidden", "Only Underwriter, UWManager and Admin roles decide reviews.");
        }

        if (request.Action is not (ReviewActions.Accept or ReviewActions.Override or ReviewActions.Reject))
        {
            return ApiResult.Error(400, "bad-action", "action must be accept, override or reject.");
        }

        if (request.Action == ReviewActions.Override && (request.Overrides is not { Count: > 0 } || request.Overrides.Any(o => string.IsNullOrWhiteSpace(o.Rationale))))
        {
            return ApiResult.Error(400, "bad-overrides", "override needs at least one { fieldPath, newValue, rationale } with a rationale.");
        }

        var item = await Records.GetReviewAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return NotFound("review", documentId);
        }

        if (item.State != "pending")
        {
            return ApiResult.Error(409, "not-pending", $"Review {documentId} is {item.State}.");
        }

        var decision = new ReviewDecision(documentId, request.Action, request.Overrides ?? [], request.PromoteToFormat, request.Rationale, caller.UserId, caller.Role,
            runtime.Clock.GetUtcNow());
        if (item.Reopened)
        {
            return await new DocumentCommands(runtime).DecideReopenedAsync(decision, cancellationToken).ConfigureAwait(false); // 12b: applied now
        }

        await orchestrations.RaiseAsync(item.UploadId, OrchestratorNames.ReviewDecisionEvent, decision, cancellationToken).ConfigureAwait(false);
        return new ApiResult(202, decision);
    }

    // ------------------------------------------------------------------ formats

    public async Task<ApiResult> ListFormatsAsync(CancellationToken cancellationToken = default)
    {
        var summaries = new List<FormatSummary>();
        foreach (var entry in await runtime.Registry.GetIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await runtime.Registry.GetAsync(entry.FormatId, entry.Version, cancellationToken).ConfigureAwait(false) is { } spec)
            {
                summaries.Add(await SummaryAsync(spec, cancellationToken).ConfigureAwait(false));
            }
        }

        return ApiResult.Ok(summaries.OrderBy(s => s.FormatId, StringComparer.Ordinal).ThenBy(s => s.Version).ToList());
    }

    public async Task<ApiResult> GetFormatAsync(string formatId, int? version, CancellationToken cancellationToken = default)
    {
        var spec = await runtime.Registry.GetAsync(formatId, version, cancellationToken).ConfigureAwait(false);
        return spec is null ? NotFound("format", formatId)
            : ApiResult.Ok(new { summary = await SummaryAsync(spec, cancellationToken).ConfigureAwait(false), spec = JsonDocument.Parse(FormatJson.Write(spec)).RootElement });
    }

    /// <summary>
    /// Pre-bake-off registry reset (08c Answers 1, brief 08d): retires every learned version that is not already retired, so
    /// matching starts from the hand specs and an empty learned set. Admin only; reason required; one <c>formats.reset</c>
    /// audit event naming every retired ref, plus each version's lifecycle record. Retired specs stay for lineage.
    /// <paramref name="dryRun"/> lists what would be retired and changes nothing.
    /// </summary>
    public async Task<ApiResult> ResetLearnedFormatsAsync(Caller caller, string? reason, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (caller.Role is not Roles.Admin)
        {
            return ApiResult.Error(403, "forbidden", "Only Admin resets the format registry.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return ApiResult.Error(400, "no-reason", "Send { reason } — the reset is audited.");
        }

        var retired = new List<(string FormatId, int Version)>();
        var kept = 0;
        foreach (var entry in await runtime.Registry.GetIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await runtime.Registry.GetAsync(entry.FormatId, entry.Version, cancellationToken).ConfigureAwait(false) is not { } spec)
            {
                continue;
            }

            if (spec.CreatedBy == "hand" || await FormatLifecycle.StatusAsync(runtime.Registry, spec, cancellationToken).ConfigureAwait(false) == FormatLifecycle.Retired)
            {
                kept++;
                continue;
            }

            retired.Add((spec.FormatId, spec.Version));
        }

        var at = runtime.Clock.GetUtcNow();
        var refs = retired.Select(r => $"{r.FormatId}@{r.Version}").ToList();
        if (!dryRun)
        {
            foreach (var (formatId, version) in retired)
            {
                await FormatLifecycle.RetireAsync(runtime.Registry, formatId, version, caller.UserId, $"reset: {reason}", at, cancellationToken).ConfigureAwait(false);
            }

            await Records.AuditAsync(new AuditEvent(at, caller.UserId, caller.Role, "formats.reset", "-", null,
                    Rationale: $"{reason} · retired {refs.Count} learned version(s): {string.Join(", ", refs)}"),
                new Actor(caller.UserId, caller.Role, "api"), cancellationToken).ConfigureAwait(false);
        }

        return ApiResult.Ok(new FormatResetResult(dryRun, refs, kept, at));
    }

    /// <summary>Retires a format version (Admin, UWManager): hidden from matching, kept for lineage; audited.</summary>
    public async Task<ApiResult> RetireFormatAsync(Caller caller, string formatId, int version, string? reason, CancellationToken cancellationToken = default)
    {
        if (caller.Role is not (Roles.Admin or Roles.UWManager))
        {
            return ApiResult.Error(403, "forbidden", "Only Admin and UWManager retire formats.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return ApiResult.Error(400, "no-reason", "Send { reason } — retirement is audited.");
        }

        var spec = await runtime.Registry.GetAsync(formatId, version, cancellationToken).ConfigureAwait(false);
        if (spec is null)
        {
            return NotFound("format", $"{formatId}@{version}");
        }

        var at = runtime.Clock.GetUtcNow();
        await FormatLifecycle.RetireAsync(runtime.Registry, formatId, version, caller.UserId, reason, at, cancellationToken).ConfigureAwait(false);
        await Records.AuditAsync(new AuditEvent(at, caller.UserId, caller.Role, "format.retire", "-", null, Rationale: $"{spec.Ref}: {reason}"),
            new Actor(caller.UserId, caller.Role, "api"), cancellationToken).ConfigureAwait(false);
        return ApiResult.Ok(await SummaryAsync(spec, cancellationToken).ConfigureAwait(false));
    }

    private async Task<FormatSummary> SummaryAsync(CarrierFormat spec, CancellationToken cancellationToken) =>
        new(spec.FormatId, spec.Version, spec.CarrierName, spec.FileKind, spec.CreatedBy, spec.CreatedAt,
            await FormatLifecycle.StatusAsync(runtime.Registry, spec, cancellationToken).ConfigureAwait(false), spec.Supersedes, spec.Learning?.VerificationGate);

    // ------------------------------------------------------------------ webhook test sink

    public async Task<ApiResult> ReceiveWebhookAsync(byte[] body, string? signature, string? secret, CancellationToken cancellationToken = default)
    {
        var valid = secret is { Length: > 0 } && signature is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(HmacWebhookSender.Sign(secret, body)), Encoding.UTF8.GetBytes(signature));
        var at = runtime.Clock.GetUtcNow();
        await Store.PutAsync(Containers.Extractions, $"webhooks/received/{at:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.json",
            BinaryData.FromString(JsonSerializer.Serialize(new { at, signatureValid = valid, body = Encoding.UTF8.GetString(body) })), true, cancellationToken)
            .ConfigureAwait(false);
        return valid ? ApiResult.Ok(new { received = true }) : ApiResult.Error(401, "bad-signature", "X-LossRun-Signature does not match the body.");
    }

    // ------------------------------------------------------------------ access

    /// <summary>Applicants see only their own uploads; other roles see all.</summary>
    public async Task<UploadManifest?> ManifestFor(Caller caller, string uploadId, CancellationToken cancellationToken)
    {
        var manifest = await Records.GetManifestAsync(uploadId, cancellationToken).ConfigureAwait(false);
        return manifest is not null && (caller.SeesAllUploads || manifest.Submission.UploaderId == caller.UserId) ? manifest : null;
    }

    private async Task<(DocumentResult? Result, ApiResult? Error)> ResultFor(Caller caller, string documentId, CancellationToken cancellationToken)
    {
        var uploadId = await Records.UploadOfDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (uploadId is null || await ManifestFor(caller, uploadId, cancellationToken).ConfigureAwait(false) is null)
        {
            return (null, NotFound("document", documentId));
        }

        var result = await Records.GetResultAsync(documentId, cancellationToken).ConfigureAwait(false);
        return result is null ? (null, ApiResult.Error(409, "not-ready", $"Document {documentId} is still processing.")) : (result, null);
    }

    private async Task<(DocumentGraph? Graph, ApiResult? Error)> GraphFor(Caller caller, string documentId, CancellationToken cancellationToken)
    {
        var uploadId = await Records.UploadOfDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (uploadId is null || await ManifestFor(caller, uploadId, cancellationToken).ConfigureAwait(false) is not { } manifest)
        {
            return (null, NotFound("document", documentId));
        }

        // A kept (not processed) segment has no graph of its own: its pages are the parent's (chat cites them, brief 12).
        var graphId = manifest.Items.FirstOrDefault(i => i.DocumentId == documentId) is { Status: ItemStatuses.KeptNotProcessed, ParentDocumentId: { } parent }
            ? parent : documentId;
        var graph = await Store.GetJsonAsync<DocumentGraph>(Containers.Extractions, StorePaths.Document(uploadId, graphId, "graph.json"), cancellationToken)
            .ConfigureAwait(false);
        return graph is null ? (null, NotFound("document", documentId)) : (graph, null);
    }

    private static ApiResult NotFound(string what, string id) => ApiResult.Error(404, "not-found", $"No {what} '{id}' visible to the caller.");
}

/// <summary>Quote-system payload: per-period sums and the raw claim list (feature math is brief 10's catalog).</summary>
public static class QuotePayloads
{
    public static QuotePayload From(DocumentResult result)
    {
        var d = result.Document;
        static MoneySums Sum(IEnumerable<MoneyTriplet?> triplets)
        {
            var list = triplets.Where(t => t is not null).ToList();
            return new MoneySums(list.Sum(t => t!.Paid ?? 0), list.Sum(t => t!.Reserve ?? 0), list.Sum(t => t!.Incurred ?? (t.Paid ?? 0) + (t.Reserve ?? 0)));
        }

        var periods = d.PolicyPeriods.Select(p => new QuotePeriod(p.PolicyNumber, p.EffectiveDate, p.ExpirationDate, p.Claims.Count,
            p.Claims.Count(c => c.Status is ClaimStatus.Open or ClaimStatus.Reopened),
            Sum(p.Claims.Select(c => c.Indemnity)), Sum(p.Claims.Select(c => c.Medical)), Sum(p.Claims.Select(c => c.Expense)), Sum(p.Claims.Select(c => c.Total)))).ToList();
        return new QuotePayload(result.DocumentId, d.CarrierName, d.InsuredName, d.ValuationDate, periods, d.PolicyPeriods.SelectMany(p => p.Claims).ToList());
    }
}
