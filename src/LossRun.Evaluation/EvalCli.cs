using System.Globalization;

namespace LossRun.Evaluation;

/// <summary>
/// <c>lossrun eval …</c> (brief 08):
/// <code>
/// eval generate --out &lt;corpus&gt; [--seed 8]
/// eval run      --corpus &lt;corpus&gt; --out &lt;results&gt; [--mode local|api] [--concurrency 8] [--inline] [--limit n] [--only c1,c2] [--only-blind|--only-tuning &lt;seal-manifest.json&gt;]
/// eval score    --corpus &lt;corpus&gt; --results &lt;results&gt; --out &lt;report-dir&gt; [--bootstrap 1000]
/// eval seal     --corpus &lt;corpus&gt; --out &lt;dir&gt; [--tuning 100]
/// eval import  --in &lt;folder&gt; --out &lt;corpus&gt; [--carriers carriers.csv] [--copy|--link] [--passwords a;b]   (brief 14: a real archive → manifest.json)
/// eval verify  --corpus &lt;corpus&gt; --seal &lt;seal-manifest.json&gt;   (exit 1 and the file list when a blind file changed after sealing)
/// eval truth   --archive &lt;truth.csv&gt; --aligned &lt;aligned.csv&gt; --corpus &lt;corpus&gt; [--adjudication adjudication.xlsx]   (brief 14: adjudicated alignment → truth/)
/// eval align    --archive &lt;truth.csv&gt; --results &lt;results&gt; --out &lt;dir&gt; [--corpus &lt;corpus&gt;]   (aligned.csv + adjudication.xlsx)
/// eval chat     --out &lt;dir&gt; [--corpus eval-runs/corpus-v2] [--base &lt;api&gt;] [--run &lt;key&gt; --skip-upload]   (brief 12)
/// eval chat-text --out &lt;dir&gt; [--corpus eval-runs/corpus-v3] [--base &lt;api&gt;] [--run &lt;key&gt; --skip-upload] [--large Q-LOAD-1000 --large-turns 10]   (brief 13)
/// eval study    &lt;scan-robustness|inter-carrier-cosine|classifier-skip|multi-exemplar-learn|cost-by-path&gt; --corpus … --results … --out …
/// </code>
/// </summary>
public static class EvalCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? Option(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        string Required(string name) => Option(name) ?? throw new ArgumentException($"{name} is required.");
        int Int(string name, int fallback) => Option(name) is { } v ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

        switch (args.FirstOrDefault())
        {
            case "generate":
            {
                var manifest = CorpusGenerator.Generate(Required("--out"), Int("--seed", 8), Console.WriteLine);
                Console.WriteLine($"corpus: {manifest.Entries.Count} documents, {manifest.Entries.Sum(e => e.Pages)} pages, " +
                    $"{manifest.Entries.Sum(e => e.Bytes) / 1048576.0:0.0} MB → {Option("--out")}");
                foreach (var g in manifest.Entries.GroupBy(e => (e.Carrier, e.InputType)).OrderBy(g => g.Key))
                {
                    Console.WriteLine($"  {g.Key.Carrier} {g.Key.InputType,-28} {g.Count(),4} docs {g.Sum(e => e.Pages),5} pages");
                }

                return 0;
            }

            case "golden":
                return AnalyticsEval.Golden(Required("--corpus"), Required("--out"), Int("--cases", 60), Int("--max-claims", 40));

            case "insights":
                return AnalyticsEval.Insights(Required("--corpus"), Required("--results"), Required("--out"), Option("--reference"), Option("--source") ?? "delivered");

            case "run":
                return await EvalRunner.RunAsync(Required("--corpus"), Required("--out"), Option("--mode") ?? "local", Int("--concurrency", 8), args.Contains("--inline"),
                    Option("--limit") is { } l ? int.Parse(l, CultureInfo.InvariantCulture) : null, Option("--only")?.Split(','), args.Contains("--second-opinion"),
                    Option("--only-blind") is { } sealPath ? [.. Sealing.Load(sealPath).Blind.Select(b => b.Id)]
                    : Option("--only-tuning") is { } tuningSeal ? [.. Sealing.Load(tuningSeal).Tuning.Select(t => t.Id)] : null)
                    .ConfigureAwait(false);

            case "verify":
                return Sealing.VerifyCommand(Required("--corpus"), Required("--seal"));

            case "chat":
                return await ChatEval.RunAsync(Option("--corpus") ?? "eval-runs/corpus-v2", Required("--out"), Option("--base"), Option("--run"), args.Contains("--skip-upload"))
                    .ConfigureAwait(false);

            case "chat-text":
                return await ChatTextEval.RunAsync(Option("--corpus") ?? "eval-runs/corpus-v3", Required("--out"), Option("--base"), Option("--run"), args.Contains("--skip-upload"),
                    Option("--large") ?? "Q-LOAD-1000", Int("--large-turns", 10)).ConfigureAwait(false);

            case "reconcile":
                return await Reconcile.RunAsync(Required("--billing"), Option("--runs") ?? "eval-runs", Option("--sql"),
                    DateOnly.Parse(Required("--from"), CultureInfo.InvariantCulture), DateOnly.Parse(Required("--to"), CultureInfo.InvariantCulture), Required("--out"),
                    args.Contains("--publish"), Option("--note")).ConfigureAwait(false);

            case "score":
                return Scorer.Run(Required("--corpus"), Required("--results"), Required("--out"), Int("--bootstrap", 1000));

            case "import":
                return Import.Run(Required("--in"), Required("--out"), Option("--carriers"), args.Contains("--copy"),
                    (Option("--passwords") ?? Environment.GetEnvironmentVariable("LOSSRUN_PASSWORDS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));

            case "truth":
                return TruthBuilder.Run(Required("--archive"), Required("--aligned"), Required("--corpus"), Option("--adjudication"));

            case "seal":
                return Sealing.Seal(Required("--corpus"), Required("--out"), Int("--tuning", 100), Int("--seed", 8));

            case "align":
                return Alignment.Run(Required("--archive"), Required("--results"), Required("--out"), Option("--filter"), Option("--corpus"));

            case "study":
                return await Studies.RunAsync(args.ElementAtOrDefault(1) ?? "", Required("--corpus"), Required("--results"), Required("--out"), Option)
                    .ConfigureAwait(false);

            case "replay":
            {
                // Debug aid: replay one spec on one graph (eval-runs/<run>/graphs/<id>.json) and print the verification.
                var graph = System.Text.Json.JsonSerializer.Deserialize<LossRun.Contracts.DocumentGraph>(File.ReadAllText(Required("--graph")), LossRun.Contracts.CanonicalJson.Options)!;
                var spec = LossRun.Formats.FormatJson.Parse(File.ReadAllText(Required("--spec")));
                var verification = LossRun.Learning.SpecVerifier.Verify(graph, spec, Option("--carrier") is { } hint ? new LossRun.Contracts.SubmissionContext(hint) : null);
                Console.WriteLine(verification.Summary);
                Console.WriteLine(verification.Feedback());
                Console.WriteLine($"spec {spec.FormatId}@{spec.Version} ({spec.FileKind}, {spec.ColumnMap.Count} columns); graph {graph.Tables.Count} tables, {graph.Paragraphs.Count} paragraphs");
                foreach (var o in verification.Replay.RuleOutcomes.Where(o => o.Status == LossRun.Rules.RuleStatus.Fail))
                {
                    Console.WriteLine($"  {o.RuleId} {o.Severity}: {o.Message} | fields {string.Join(",", o.AffectedFields)} | values {string.Join(",", (o.Values ?? new Dictionary<string, string>()).Select(v => $"{v.Key}={v.Value}"))} | conf {string.Join(",", o.AffectedFields.Select(f => verification.Replay.Document.Lineage?.GetValueOrDefault(f)?.Confidence?.ToString("0.00") ?? "-"))}");
                }

                return 0;
            }

            default:
                Console.Error.WriteLine("usage: lossrun eval generate|run|score|seal|align|study|replay … (see LossRun.Evaluation.EvalCli)");
                return 2;
        }
    }
}
