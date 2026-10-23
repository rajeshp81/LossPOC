using LossRun.Contracts;
using LossRun.Formats;
using LossRun.Formats.Replay;
using LossRun.Rules;

namespace LossRun.Learning;

/// <param name="Match">Fingerprint result of the first routing.</param>
/// <param name="Decision">Routing decision of the first pass (what the badge shows before learning).</param>
/// <param name="Replay">Final replay: of the matched spec, or of the newly published spec on the same document.</param>
/// <param name="Learn">Learn/delta outcome when the model was used; null on a replay hit.</param>
/// <param name="FinalTier">ReplayAccepted, Learned, Delta, or Review.</param>
public sealed record LearningResult(FingerprintMatch Match, RoutingDecision Decision, ReplayResult? Replay, LearnOutcome? Learn, string FinalTier,
    IReadOnlyList<UsageEvent> SecondOpinionUsage)
{
    public CarrierFormat? Format => Learn?.Published == true ? Learn.Spec : Match.Format;

    /// <summary>
    /// Queue a "confirm new format" review item: the document that taught a new (shadow) format, and the shadow
    /// replays after it (06 Answers 4). Processing is not held; the item asks an underwriter to confirm the format.
    /// </summary>
    public bool ConfirmNewFormat => Decision.ConfirmNewFormat || (Learn?.Published == true && Learn.Spec!.Status == FormatLifecycle.Shadow);
}

/// <summary>
/// Fingerprint → route → (replay | delta | learn) for one loss-run graph. The model runs only on Learn and
/// ReplayWithDelta; a published spec makes the next document of the format a zero-model-call replay.
/// </summary>
public sealed class LearningPipeline(IFormatRegistry registry, IEmbeddingService? embeddings, FormatLearner learner, FormatRepairer repairer,
    SecondOpinionOcr? secondOpinion = null, FormatRouter? router = null)
{
    public async Task<LearningResult> ProcessAsync(DocumentGraph graph, string runId, DateTimeOffset processedAt, SubmissionContext? submission = null,
        RuleContext? context = null, byte[]? sourcePdf = null, CancellationToken cancellationToken = default)
    {
        var memory = new FormatMemory(registry, embeddings, router);
        var (match, replay, decision) = await memory.ProcessAsync(graph, runId, processedAt, context, submission, cancellationToken).ConfigureAwait(false);

        var ocrUsage = new List<UsageEvent>();
        if (secondOpinion is { Enabled: true } && sourcePdf is not null && decision.Tier is RoutingTier.Learn or RoutingTier.Review
            && SecondOpinionOcr.PagesNeedingSecondOpinion(graph, replay) is { Count: > 0 } pages)
        {
            foreach (var page in pages)
            {
                var (_, _, usage) = await secondOpinion.MergePageAsync(graph, sourcePdf, page, runId, CanonicalData.Glossary, cancellationToken).ConfigureAwait(false);
                ocrUsage.AddRange(usage);
            }

            (match, replay, decision) = await memory.ProcessAsync(graph, runId, processedAt, context, submission, cancellationToken).ConfigureAwait(false);
        }

        switch (decision.Tier)
        {
            case RoutingTier.ReplayWithDelta when match.Format is not null && replay is not null:
            {
                var outcome = await repairer.RepairAsync(graph, match.Format, replay.UnmappedHeaders, runId, submission, sourcePdf, cancellationToken).ConfigureAwait(false);
                return new LearningResult(match, decision, outcome.Published ? outcome.Verification!.Replay : replay, outcome,
                    outcome.Published ? (outcome.Spec!.Learning?.Stage == "delta" ? "Delta" : "Learned") : "Review", ocrUsage);
            }

            case RoutingTier.Learn:
            {
                var reason = string.Join("; ", decision.Reasons);
                var outcome = await learner.LearnAsync(new LearnRequest(graph, runId, submission, match.Format, reason, sourcePdf), cancellationToken).ConfigureAwait(false);
                return new LearningResult(match, decision, outcome.Verification?.Replay, outcome, outcome.Published ? "Learned" : "Review", ocrUsage);
            }

            default:
                return new LearningResult(match, decision, replay, null, decision.Tier.ToString(), ocrUsage);
        }
    }
}
