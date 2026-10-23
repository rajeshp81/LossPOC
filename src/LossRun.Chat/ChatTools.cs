using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LossRun.Analytics;
using LossRun.Api.Contracts;
using LossRun.Contracts;
using LossRun.Data;
using LossRun.Formats;
using Microsoft.Extensions.AI;

namespace LossRun.Chat;

/// <summary>Claim filters the model may pass to <c>query_claims</c> and <c>compute_metric</c>. None of them names a scope.</summary>
public sealed record ClaimFilter
{
    [Description("open, closed, reopened, or open-or-reopened (reopened claims count as open).")]
    public string? Status { get; init; }

    [Description("indemnity (lost time) or medicalOnly.")]
    public string? ClaimType { get; init; }

    [Description("Policy year (year of the policy period's effective date).")]
    public int? PolicyYear { get; init; }

    public string? PolicyNumber { get; init; }

    [Description("Carrier name or part of it, case-insensitive.")]
    public string? Carrier { get; init; }

    public string? ClaimNumber { get; init; }

    [Description("Minimum total incurred in dollars (inclusive).")]
    public decimal? MinIncurred { get; init; }

    [Description("Maximum total incurred in dollars (inclusive).")]
    public decimal? MaxIncurred { get; init; }

    public bool? Litigated { get; init; }

    [Description("Cumulative-trauma claims only (true) or none (false), by the catalog's CT rule.")]
    public bool? CumulativeTrauma { get; init; }

    [Description("Two-letter state, e.g. CA.")]
    public string? Jurisdiction { get; init; }
}

/// <summary>What-if parameters for <c>compute_metric</c> (catalog.yaml scenario).</summary>
public sealed record MetricScenario
{
    [Description("Adjust open reserves by this percent, e.g. 10 or -20.")]
    public decimal? ReservePercent { get; init; }

    [Description("Cap each claim's incurred at this many dollars.")]
    public decimal? CapPerClaim { get; init; }

    [Description("Exclude claims whose incurred is above this many dollars.")]
    public decimal? ExcludeAbove { get; init; }

    public bool? IncludeNonCA { get; init; }
    public bool? IncludeCT { get; init; }
}

/// <summary>
/// Per-turn bookkeeping: citation refs handed to the model (S1, C1, M1 …), the tool trace as executed, metered usage.
/// Only refs registered here can become citations (<see cref="ChatService"/> validates the model's list against it).
/// </summary>
public sealed class TurnRecorder(Func<string, object, Task>? onEvent = null)
{
    private readonly Lock _gate = new();
    private int _s, _c, _m;

    public Dictionary<string, ChatCitation> Refs { get; } = new(StringComparer.Ordinal);
    public List<ChatToolCall> Trace { get; } = [];
    public List<UsageEvent> Usage { get; } = [];
    public int SearchQueries;
    public int Embeddings;
    public int ToolCalls;
    public int Chunks;

    /// <summary>Set when a per-turn cap stopped a tool (12 Answers: shown in "How this was answered").</summary>
    public string? CapNote;

    /// <summary>The cap that stopped the latest call (the trace note of that call).</summary>
    public string? LastCap;

    /// <summary>Counts a tool call; false (with <see cref="CapNote"/> set) once the turn has used its <paramref name="max"/> calls.</summary>
    public bool TryCall(int max)
    {
        lock (_gate)
        {
            if (ToolCalls >= max)
            {
                LastCap = $"tool-call cap reached ({max} per turn); answered from the results so far";
                CapNote ??= LastCap;
                return false;
            }

            ToolCalls++;
            return true;
        }
    }

    /// <summary>Reserves up to <paramref name="wanted"/> chunks of the turn's <paramref name="max"/>; the cap note is set when it cuts.</summary>
    public int TakeChunks(int wanted, int max)
    {
        lock (_gate)
        {
            var granted = Math.Max(0, Math.Min(wanted, max - Chunks));
            if (granted < wanted)
            {
                LastCap = $"chunk cap reached ({max} document chunks per turn)";
                CapNote ??= LastCap;
            }

            Chunks += granted;
            return granted;
        }
    }

    /// <summary>Every document id any tool returned this turn (the leakage check reads it).</summary>
    public HashSet<string> DocumentsReturned { get; } = new(StringComparer.Ordinal);

    public string Add(char kind, ChatCitation citation)
    {
        lock (_gate)
        {
            var id = kind switch { 'S' => $"S{++_s}", 'C' => $"C{++_c}", _ => $"M{++_m}" };
            Refs[id] = citation with { Ref = id };
            if (citation.DocumentId is { } d)
            {
                DocumentsReturned.Add(d);
            }

            return id;
        }
    }

    public async Task TraceAsync(ChatToolCall call)
    {
        lock (_gate)
        {
            Trace.Add(call);
        }

        if (onEvent is not null)
        {
            await onEvent("tool", call).ConfigureAwait(false);
        }
    }

    public ICostMeter Meter => new RecorderMeter(this);

    private sealed class RecorderMeter(TurnRecorder recorder) : ICostMeter
    {
        public ValueTask RecordAsync(UsageEvent usage, CancellationToken cancellationToken = default)
        {
            lock (recorder._gate)
            {
                recorder.Usage.Add(usage);
            }

            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// The three server-side tools of a chat turn (ADR 0002), bound to one scope. The scope is a constructor argument the
/// HTTP layer resolved from the authenticated request; it is pushed into every query (the search filter, the document
/// list the claims load from) and re-checked on every result before it is returned to the model.
/// </summary>
public sealed class ChatTools(ChatScope scope, IReadOnlyList<ScopedDocument> documents, IChatSearch search, IEmbeddingService embeddings, IRecordStore records,
    TurnRecorder recorder, string turnId, string searchRegion)
{
    public const int MaxSearchResults = 6;

    /// <summary>Per-turn caps (12 Answers): tool calls and document chunks returned to the model.</summary>
    public const int MaxToolCalls = 6;
    public const int MaxChunksPerTurn = 12;

    /// <summary>A capped call is still traced (with the cap as its note) so "How this was answered" shows where the turn stopped.</summary>
    private async Task<object> CapReachedAsync(string tool, object arguments)
    {
        await recorder.TraceAsync(new ChatToolCall(tool, JsonSerializer.Serialize(arguments), 0, 0, Note: recorder.LastCap)).ConfigureAwait(false);
        return new { results = Array.Empty<object>(), note = recorder.LastCap + ". Answer with what you have." };
    }
    public const int SnippetChars = 1800;
    public const int MaxClaimRows = 25;

    private readonly HashSet<string> _allowed = documents.Where(scope.Admits).Select(d => d.DocumentId).ToHashSet(StringComparer.Ordinal);
    private Loaded? _loaded;

    public IList<AITool> AsAITools() =>
    [
        AIFunctionFactory.Create(SearchDocumentsAsync, "search_documents",
            "Search the text of the documents in scope (loss-run pages, payroll reports, letters …). Returns page chunks with refs S1, S2 … to cite."),
        AIFunctionFactory.Create(QueryClaimsAsync, "query_claims",
            "Query the extracted claims in scope with filters. Returns matching claim rows (refs C1, C2 … to cite) and totals over all matches (count, incurred, paid, reserve)."),
        AIFunctionFactory.Create(ComputeMetricAsync, "compute_metric",
            "Compute one analytics-catalog metric over the claims in scope, optionally filtered or under a what-if scenario. Returns the value with ref M1, M2 … to cite. Metrics: "
            + string.Join("; ", Catalog.Embedded.Metrics.Select(m => $"{m.Name} ({m.Label})"))),
    ];

    // ------------------------------------------------------------------ search_documents

    [Description("Searches the documents in scope.")]
    public async Task<object> SearchDocumentsAsync(
        [Description("What to look for, in words (e.g. 'payroll report 2023', 'broker letter request').")] string query,
        [Description("How many chunks (1–6).")] int top = 4,
        CancellationToken cancellationToken = default)
    {
        if (!recorder.TryCall(MaxToolCalls))
        {
            return await CapReachedAsync("search_documents", new { query, top }).ConfigureAwait(false);
        }

        var stopwatch = Stopwatch.StartNew();
        top = recorder.TakeChunks(Math.Clamp(top, 1, MaxSearchResults), MaxChunksPerTurn);
        if (top == 0)
        {
            return await CapReachedAsync("search_documents", new { query }).ConfigureAwait(false);
        }

        var vector = (await embeddings.EmbedAsync(query, turnId, turnId, cancellationToken).ConfigureAwait(false)).Vector;
        Interlocked.Increment(ref recorder.Embeddings);
        Interlocked.Increment(ref recorder.SearchQueries);
        await recorder.Meter.RecordAsync(new UsageEvent(turnId, turnId, Ingestion.Metering.CostCalculator.ChatStage, "AISearch", "semanticQueries", 1, "query", null, null, searchRegion,
            DateTimeOffset.UtcNow, $"{turnId}-q{recorder.SearchQueries}"), cancellationToken).ConfigureAwait(false);

        var hits = await search.SearchAsync(scope, query, vector, top, cancellationToken).ConfigureAwait(false);
        var admitted = hits.Where(h => scope.Admits(h.Chunk)).ToList(); // post-filter: the index is trusted, but not with scope
        var results = admitted.Select(h =>
        {
            var c = h.Chunk;
            var label = c.Page is { } p ? $"{c.FileName} · p.{p}" : c.Sheet is { } s ? $"{c.FileName} · {s}" : c.FileName;
            var id = recorder.Add('S', new ChatCitation("", "page", label, c.DocumentId, c.Page, c.Sheet, FileName: c.FileName, QuoteId: c.QuoteId));
            return new
            {
                @ref = id, fileName = c.FileName, page = c.Page, sheet = c.Sheet, classification = c.Classification, carrier = c.Carrier,
                text = c.Markdown.Length > SnippetChars ? c.Markdown[..SnippetChars] + " …" : c.Markdown,
            };
        }).ToList();

        await recorder.TraceAsync(new ChatToolCall("search_documents", JsonSerializer.Serialize(new { query, top }), results.Count, stopwatch.ElapsedMilliseconds,
            hits.Count - admitted.Count, hits.Count == admitted.Count ? null : "results outside the scope were dropped")).ConfigureAwait(false);
        return new { results, note = results.Count == 0 ? "No text in the documents in scope matches." : null };
    }

    // ------------------------------------------------------------------ query_claims

    [Description("Queries claims in scope.")]
    public async Task<object> QueryClaimsAsync(
        [Description("Filters; all optional.")] ClaimFilter? filter = null,
        [Description("incurred_desc (default), incurred_asc, date_of_injury, date_reported.")] string? orderBy = null,
        [Description("Rows to return (1–25); totals always cover every match.")] int limit = 10,
        [Description("adjusted (after underwriter overrides, default) or reported (as the carrier printed).")] string? view = null,
        CancellationToken cancellationToken = default)
    {
        if (!recorder.TryCall(MaxToolCalls))
        {
            return await CapReachedAsync("query_claims", new { filter, orderBy, limit, view }).ConfigureAwait(false);
        }

        var stopwatch = Stopwatch.StartNew();
        var loaded = await LoadAsync(view, cancellationToken).ConfigureAwait(false);
        var matches = Filter(loaded, filter).ToList();
        IEnumerable<AnalyticsClaim> ordered = orderBy switch
        {
            "incurred_asc" => matches.OrderBy(Incurred),
            "date_of_injury" => matches.OrderBy(c => c.DateOfInjury, StringComparer.Ordinal),
            "date_reported" => matches.OrderBy(c => c.DateReported, StringComparer.Ordinal),
            _ => matches.OrderByDescending(Incurred),
        };
        var rows = ordered.Take(Math.Clamp(limit, 1, MaxClaimRows)).Select(c =>
        {
            var doc = loaded.Documents[DocumentOf(c.Id)];
            var (p, i) = Position(c.Id);
            var path = $"policyPeriods[{p}].claims[{i}]";
            var page = doc.Document.Lineage?.GetValueOrDefault(path + ".claimNumber")?.Page;
            var file = loaded.FileNames.GetValueOrDefault(doc.DocumentId) ?? doc.Document.CarrierName ?? doc.DocumentId;
            var id = recorder.Add('C', new ChatCitation("", "claim", $"{c.ClaimNumber ?? "claim"} · {file}{(page is { } pg ? $" · p.{pg}" : "")}", doc.DocumentId, page,
                FieldPath: path + ".total.incurred", ClaimId: c.Id, FileName: file, QuoteId: loaded.Quotes.GetValueOrDefault(doc.DocumentId)));
            return new
            {
                @ref = id, claimNumber = c.ClaimNumber, carrier = doc.Document.CarrierName, policyNumber = c.PolicyNumber, policyYear = c.PolicyYear,
                dateOfInjury = c.DateOfInjury, dateReported = c.DateReported, dateClosed = c.DateClosed, status = c.Status, claimType = c.ClaimType,
                incurred = Dollars(Incurred(c)), paid = Dollars(Paid(c)), reserve = Dollars(Incurred(c) - Paid(c)),
                indemnityIncurred = Dollars(c.IndemnityPaidCents + c.IndemnityReserveCents), medicalIncurred = Dollars(c.MedicalPaidCents + c.MedicalReserveCents),
                expenseIncurred = Dollars(c.ExpensePaidCents + c.ExpenseReserveCents), litigated = c.Litigation, cumulativeTrauma = FeatureEngine.IsCumulativeTrauma(c),
                jurisdiction = c.Jurisdiction,
            };
        }).ToList();

        var totals = new
        {
            claims = matches.Count,
            open = matches.Count(c => c.Status is "open" or "reopened"),
            incurred = Dollars(matches.Sum(Incurred)),
            paid = Dollars(matches.Sum(Paid)),
            reserve = Dollars(matches.Sum(c => Incurred(c) - Paid(c))),
            documents = matches.Select(c => DocumentOf(c.Id)).Distinct().Count(),
        };
        await recorder.TraceAsync(new ChatToolCall("query_claims", JsonSerializer.Serialize(new { filter, orderBy, limit, view }), rows.Count, stopwatch.ElapsedMilliseconds,
            loaded.Dropped)).ConfigureAwait(false);
        return new { totals, rows, view = loaded.View, note = loaded.Note };
    }

    // ------------------------------------------------------------------ compute_metric

    [Description("Computes a catalog metric over claims in scope.")]
    public async Task<object> ComputeMetricAsync(
        [Description("Catalog metric name, e.g. incurred_total, open_claim_count, ct_share, severity_all.")] string metric,
        [Description("Restrict the claims first; optional.")] ClaimFilter? filter = null,
        [Description("What-if; optional.")] MetricScenario? scenario = null,
        [Description("adjusted (default) or reported.")] string? view = null,
        CancellationToken cancellationToken = default)
    {
        if (!recorder.TryCall(MaxToolCalls))
        {
            return await CapReachedAsync("compute_metric", new { metric, filter, scenario, view }).ConfigureAwait(false);
        }

        var stopwatch = Stopwatch.StartNew();
        var def = Catalog.Embedded.Metrics.FirstOrDefault(m => m.Name == metric);
        if (def is null)
        {
            await recorder.TraceAsync(new ChatToolCall("compute_metric", JsonSerializer.Serialize(new { metric }), 0, stopwatch.ElapsedMilliseconds, Note: "unknown metric"))
                .ConfigureAwait(false);
            return new { error = $"Unknown metric '{metric}'. Use one of: {string.Join(", ", Catalog.Embedded.Metrics.Select(m => m.Name))}." };
        }

        var loaded = await LoadAsync(view, cancellationToken).ConfigureAwait(false);
        var keep = Filter(loaded, filter).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var s = new Scenario
        {
            ExcludeClaimIds = [.. loaded.Input.Claims.Select(c => c.Id).Where(id => !keep.Contains(id))],
            ReserveFactorBps = (int)Math.Round((scenario?.ReservePercent ?? 0) * 100),
            CapPerClaimCents = scenario?.CapPerClaim is { } cap ? (long)Math.Round(cap * 100) : null,
            ExcludeCatastrophicAboveCents = scenario?.ExcludeAbove is { } ex ? (long)Math.Round(ex * 100) : null,
            IncludeNonCA = scenario?.IncludeNonCA ?? true,
            IncludeCT = scenario?.IncludeCT ?? true,
        };
        var snapshot = FeatureEngine.Compute(loaded.Input, s.IsBaseline ? null : s, loaded.View);
        var m = snapshot[metric];
        var value = m.Value is { } v ? v / (decimal)Math.Pow(10, m.Scale) : (decimal?)null;
        var id = recorder.Add('M', new ChatCitation("", "metric", $"{def.Label} · catalog {Catalog.Embedded.Version}", Metric: metric));
        await recorder.TraceAsync(new ChatToolCall("compute_metric", JsonSerializer.Serialize(new { metric, filter, scenario, view }), 1, stopwatch.ElapsedMilliseconds,
            loaded.Dropped)).ConfigureAwait(false);
        return new
        {
            @ref = id, metric, label = def.Label, unit = m.Unit, value, text = Text(value, m.Unit), notMeasurable = m.NotMeasurable,
            claimsIncluded = snapshot.Included, contributors = m.Contributors?.Count ?? snapshot.Included,
            breakdown = m.Breakdown?.Take(10).Select(b => new { key = b.Key, value = b.Value is { } bv ? bv / (decimal)Math.Pow(10, m.Scale) : (decimal?)null }),
            catalogVersion = Catalog.Embedded.Version, view = loaded.View,
        };
    }

    // ------------------------------------------------------------------ loading (scope-bound)

    private sealed record Loaded(string View, AnalyticsInput Input, Dictionary<string, DocumentResult> Documents, Dictionary<string, string> FileNames,
        Dictionary<string, string?> Quotes, int Dropped, string? Note);

    private async Task<Loaded> LoadAsync(string? view, CancellationToken cancellationToken)
    {
        var v = view == AccountBuilder.AsReported ? AccountBuilder.AsReported : AccountBuilder.AsAdjusted;
        if (_loaded?.View == v)
        {
            return _loaded;
        }

        var results = new Dictionary<string, DocumentResult>(StringComparer.Ordinal);
        var accounts = new List<AccountDocument>();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var quotes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var claims = 0;
        string? note = null;
        // One cached batch (brief 13: per document it was result + overrides + manifest, ~4.6 s on a 34-document quote).
        var scoped = documents.Where(d => _allowed.Contains(d.DocumentId)).ToList();
        var loaded = (await ResultCache.GetAsync(records, [.. scoped.Select(d => (d.DocumentId, d.Revision))], cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.Result.DocumentId, StringComparer.Ordinal);
        foreach (var d in scoped)
        {
            if (!loaded.TryGetValue(d.DocumentId, out var hit))
            {
                continue;
            }

            var result = hit.Result;

            claims += result.Document.PolicyPeriods.Sum(p => p.Claims.Count);
            if (claims > QuoteLimits.MaxClaims)
            {
                note = $"Only the first {results.Count} documents were read ({QuoteLimits.MaxClaims}-claim limit); narrow the scope for complete totals.";
                break;
            }

            var overrides = hit.Overrides;
            results[d.DocumentId] = result;
            quotes[d.DocumentId] = d.QuoteId;
            accounts.Add(new AccountDocument(d.DocumentId, result.Document,
                [.. overrides.Select(o => new OverrideRecord(o.Id, o.DocumentId, o.FieldPath, o.OldValue, o.NewValue, o.Rationale, o.UserId, o.AtUtc))]));
            if (d.FileName is { } file)
            {
                files[d.DocumentId] = file;
            }
            else if (await records.GetManifestAsync(d.UploadId, cancellationToken).ConfigureAwait(false) is { } manifest
                && manifest.Items.FirstOrDefault(i => i.DocumentId == d.DocumentId) is { } item)
            {
                files[d.DocumentId] = item.FileName; // Blob mode: no file name in the scope row
            }
        }

        var input = AccountBuilder.Build(scope.QuoteId, accounts, v, scope.QuoteId is { } q ? Context(await records.GetQuoteContextAsync(q, cancellationToken).ConfigureAwait(false)) : null);
        // Post-filter: every claim id is {documentId}/{period}/{claim}; anything outside the scope's documents is dropped.
        var inScope = input.Claims.Where(c => _allowed.Contains(DocumentOf(c.Id))).ToList();
        var dropped = input.Claims.Count - inScope.Count;
        _loaded = new Loaded(v, input with { Claims = inScope }, results, files, quotes, dropped, note);
        return _loaded;
    }

    /// <summary>The quote's submission context as engine input (same rule as QuoteAnalytics.ToAnalytics).</summary>
    private static AnalyticsContext? Context(QuoteContext? q)
    {
        if (q is null)
        {
            return null;
        }

        static Dictionary<int, long>? ByYear(IReadOnlyList<PeriodExposure>? periods, decimal scale) => periods is { Count: > 0 }
            ? periods.GroupBy(p => p.EffectiveDate.Year).ToDictionary(g => g.Key, g => (long)Math.Round(g.Sum(p => p.Amount) * scale, MidpointRounding.AwayFromZero))
            : null;
        return new AnalyticsContext(q.QuoteId, null, ByYear(q.PayrollByPeriod, 100), ByYear(q.FteByPeriod, 1), q.LastDayWorked?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static IEnumerable<AnalyticsClaim> Filter(Loaded loaded, ClaimFilter? f)
    {
        IEnumerable<AnalyticsClaim> q = loaded.Input.Claims.Where(c => c.LineOfBusiness is null || c.LineOfBusiness.Trim().Equals("WC", StringComparison.OrdinalIgnoreCase));
        if (f is null)
        {
            return q;
        }

        if (f.Status is { } s)
        {
            q = s == "open-or-reopened" ? q.Where(c => c.Status is "open" or "reopened") : q.Where(c => string.Equals(c.Status, s, StringComparison.OrdinalIgnoreCase));
        }

        if (f.ClaimType is { } t) q = q.Where(c => string.Equals(c.ClaimType, t, StringComparison.OrdinalIgnoreCase));
        if (f.PolicyYear is { } y) q = q.Where(c => c.PolicyYear == y);
        if (f.PolicyNumber is { } pn) q = q.Where(c => string.Equals(c.PolicyNumber, pn, StringComparison.OrdinalIgnoreCase));
        if (f.ClaimNumber is { } cn) q = q.Where(c => string.Equals(c.ClaimNumber, cn, StringComparison.OrdinalIgnoreCase));
        if (f.Carrier is { } carrier)
        {
            q = q.Where(c => loaded.Documents[DocumentOf(c.Id)].Document.CarrierName?.Contains(carrier, StringComparison.OrdinalIgnoreCase) == true);
        }

        if (f.MinIncurred is { } min) q = q.Where(c => Incurred(c) >= (long)Math.Round(min * 100));
        if (f.MaxIncurred is { } max) q = q.Where(c => Incurred(c) <= (long)Math.Round(max * 100));
        if (f.Litigated is { } lit) q = q.Where(c => (c.Litigation == true) == lit);
        if (f.CumulativeTrauma is { } ct) q = q.Where(c => FeatureEngine.IsCumulativeTrauma(c) == ct);
        if (f.Jurisdiction is { } j) q = q.Where(c => string.Equals(c.Jurisdiction?.Trim(), j, StringComparison.OrdinalIgnoreCase));
        return q;
    }

    private static string DocumentOf(string claimId) => claimId[..claimId.IndexOf('/', StringComparison.Ordinal)];

    private static (int Period, int Claim) Position(string claimId)
    {
        var parts = claimId.Split('/');
        return (int.Parse(parts[^2], CultureInfo.InvariantCulture), int.Parse(parts[^1], CultureInfo.InvariantCulture));
    }

    private static long Paid(AnalyticsClaim c) => c.IndemnityPaidCents + c.MedicalPaidCents + c.ExpensePaidCents;

    private static long Incurred(AnalyticsClaim c) => Paid(c) + c.IndemnityReserveCents + c.MedicalReserveCents + c.ExpenseReserveCents;

    private static decimal Dollars(long cents) => cents / 100m;

    private static string? Text(decimal? value, string unit) => value is not { } v ? null : unit switch
    {
        "money" => v.ToString("$#,##0.00", CultureInfo.InvariantCulture),
        "ratio" => (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + " %",
        "days" => v.ToString("0.0", CultureInfo.InvariantCulture) + " days",
        "rate" => v.ToString("0.######", CultureInfo.InvariantCulture),
        _ => v.ToString("#,##0", CultureInfo.InvariantCulture),
    };
}

/// <summary>The claims payload limit shared with QuoteAnalytics (underwriter-analytics.md KQ2).</summary>
public static class QuoteLimits
{
    public const int MaxClaims = 5000;
}
