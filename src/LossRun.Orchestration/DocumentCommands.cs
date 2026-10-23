using LossRun.Api.Contracts;
using LossRun.Contracts;
using LossRun.Data;

namespace LossRun.Orchestration;

/// <summary>
/// Document actions outside the upload orchestration (brief 12b): reopen a processed document for review (11 Answers 2),
/// decide a reopened review, and an underwriter's direct override. The orchestration that waited for review decisions
/// has finished for these documents, so the decision is applied here through the same command path
/// (<see cref="DocumentEdits"/> → <see cref="IRecordStore.TryApplyDecisionAsync"/>: overrides, lineage, re-validation,
/// audit, feature-snapshot invalidation) and announced as <c>review.decided</c>.
/// </summary>
public sealed class DocumentCommands(LossRunRuntime runtime)
{
    /// <summary>Retries when another decision took the document's next revision first (concurrent overrides).</summary>
    public const int MaxAttempts = 5;

    private IRecordStore Records => runtime.RecordStore;

    /// <summary><c>POST /reviews/{documentId}/reopen</c>.</summary>
    public async Task<ApiResult> ReopenAsync(Caller caller, string documentId, ReopenRequest? body, CancellationToken cancellationToken = default)
    {
        if (!caller.IsReviewer)
        {
            return ApiResult.Error(403, "forbidden", "Underwriter, UWManager and Admin roles reopen reviews.");
        }

        if (string.IsNullOrWhiteSpace(body?.Reason))
        {
            return ApiResult.Error(400, "no-reason", "Send { reason } — the reopen is audited.");
        }

        var result = await Records.GetResultAsync(documentId, cancellationToken).ConfigureAwait(false);
        var uploadId = await Records.UploadOfDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (result is null || uploadId is null)
        {
            return ApiResult.Error(404, "not-found", $"No processed document '{documentId}'.");
        }

        var existing = await Records.GetReviewAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (existing?.State == "pending")
        {
            return ApiResult.Error(409, "already-in-review", $"Document {documentId} already has an open review.");
        }

        var now = runtime.Clock.GetUtcNow();
        var reason = body.Reason.Trim();
        var item = new ReviewItem
        {
            DocumentId = documentId, UploadId = uploadId, Kind = ReviewKinds.DocumentReview, State = "pending", Reopened = true, OpenedAt = now,
            Reasons = [$"reopened by {caller.UserId} ({caller.Role}): {reason}"], Badge = existing?.Badge, FormatRef = result.FormatRef,
        };
        result.ReviewState = "reopened";
        await Records.ReopenReviewAsync(item, result, new Actor(caller.UserId, caller.Role, "api"), reason, cancellationToken).ConfigureAwait(false);
        await Records.UpdateManifestAsync(uploadId, m =>
        {
            var manifest = m ?? throw new InvalidOperationException($"Manifest of {uploadId} is missing.");
            if (manifest.Items.FirstOrDefault(i => i.DocumentId == documentId) is { } i)
            {
                (i.Status, i.ReviewKind, i.Reason) = (ItemStatuses.AwaitingReview, ReviewKinds.DocumentReview, item.Reasons[0]);
            }

            manifest.Status = UploadStatuses.AwaitingReview;
            return manifest;
        }, Actor.System, cancellationToken).ConfigureAwait(false);
        return new ApiResult(201, item);
    }

    /// <summary>A decision on a reopened review: applied now (the upload orchestration is no longer waiting).</summary>
    public async Task<ApiResult> DecideReopenedAsync(ReviewDecision decision, CancellationToken cancellationToken = default)
    {
        var outcome = await new UploadActivities(runtime).ApplyDecisionAsync(decision, cancellationToken).ConfigureAwait(false);
        return ApiResult.Ok(new { decision, outcome });
    }

    /// <summary><c>POST /documents/{documentId}/overrides</c>: an underwriter corrects values on a processed document.</summary>
    public async Task<ApiResult> OverrideAsync(Caller caller, string documentId, OverrideRequest? body, CancellationToken cancellationToken = default)
    {
        if (!caller.IsReviewer)
        {
            return ApiResult.Error(403, "forbidden", "Underwriter, UWManager and Admin roles override values.");
        }

        if (body is not { Overrides.Count: > 0 } || string.IsNullOrWhiteSpace(body.Rationale) || body.Overrides.Any(o => string.IsNullOrWhiteSpace(o.Rationale) || string.IsNullOrWhiteSpace(o.FieldPath)))
        {
            return ApiResult.Error(400, "bad-overrides", "Send { overrides: [{ fieldPath, newValue, rationale }], rationale }.");
        }

        var head = await Records.DocumentHeadAsync(documentId, cancellationToken).ConfigureAwait(false);
        var current = head is null ? null : await Records.GetResultAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (head is null || current is null)
        {
            return ApiResult.Error(404, "not-found", $"No processed document '{documentId}'.");
        }

        // A pending document review blocks overrides (decide it instead); a pending format confirmation does not: the values are
        // processed and the reviewer confirms the format, not the numbers.
        if (head is { ReviewState: "pending", ReviewKind: ReviewKinds.DocumentReview })
        {
            return ApiResult.Error(409, "in-review", $"Document {documentId} has an open review; decide it instead.");
        }

        var uploadId = head.UploadId;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var before = attempt == 1 ? current : (await Records.GetResultAsync(documentId, cancellationToken).ConfigureAwait(false))!;
            var decision = new ReviewDecision(documentId, ReviewActions.Override, body.Overrides, false, body.Rationale, caller.UserId, caller.Role, runtime.Clock.GetUtcNow());
            DocumentResult after;
            IReadOnlyList<FieldChange> changes;
            try
            {
                (after, changes) = DocumentEdits.Apply(before, decision);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or FormatException)
            {
                return ApiResult.Error(400, "bad-field-path", e.Message);
            }

            // One round trip (dbo.ApplyDecision): the decision and its review.decided notification commit together.
            IReadOnlyList<OutboxMessage> decided = [LossRunRuntime.DecidedEvent(head.QuoteId, uploadId, after, decision)];
            if (await Records.TryApplyDecisionAsync(new DecisionRecord(uploadId, before, after, decision, changes, false), cancellationToken, decided).ConfigureAwait(false))
            {
                runtime.PublishSoon(decided);
                var hard = after.RuleOutcomes.Count(o => o.Status == LossRun.Rules.RuleStatus.Fail && o.Severity == LossRun.Rules.RuleSeverity.Hard);
                return ApiResult.Ok(new OverrideResult(documentId, after.Revision, changes.Count(c => c.Kind == "override"), hard, attempt, decision.At));
            }

            await Task.Delay(Random.Shared.Next(10, 40) * attempt, cancellationToken).ConfigureAwait(false);
        }

        return ApiResult.Error(409, "conflict", $"Document {documentId} kept changing; {MaxAttempts} attempts. Retry.");
    }
}
