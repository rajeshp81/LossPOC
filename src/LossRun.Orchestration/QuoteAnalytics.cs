using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LossRun.Analytics;
using LossRun.Api.Contracts;
using LossRun.Contracts;
using LossRun.Data;

namespace LossRun.Orchestration;

/// <summary>
/// Use Case 2 analytics over a quote (brief 10 §4): cached baseline feature snapshots, server what-if, the per-account claims
/// payload the client recomputes from, the catalog, and quote payload v2. Underwriting roles only (an applicant sees the
/// upload, not the analytics). Baselines cache in two levels: an in-process L1 keyed by the quote's document revisions (an
/// override bumps a revision, so a stale entry can never match) and dbo.FeatureSnapshot / Blob as L2, which the command
/// handler invalidates on any claim change.
/// </summary>
public sealed class QuoteAnalytics(LossRunRuntime runtime)
{
    /// <summary>The claims payload the client holds (underwriter-analytics.md KQ2: 1–5K claims per account).</summary>
    public const int MaxClaims = 5000;

    private const int L1Capacity = 256;
    private static readonly ConcurrentDictionary<FeatureSnapshotKey, string> L1 = new();

    /// <summary>
    /// Parsed document results by (id, revision), brief 12b: deserializing a 1,000-claim account's result JSON took 1.4–2.8 s
    /// per request; an override bumps one revision, so only that document reloads. A revision is immutable, so an entry is never stale.
    /// </summary>
    private const int DocumentCacheCapacity = 4000;
    private static readonly ConcurrentDictionary<(string Id, int Revision), QuoteResult> DocumentCache = new();

    private IRecordStore Records => runtime.RecordStore;

    public sealed record Account(string QuoteId, IReadOnlyList<DocumentResult> Documents, IReadOnlyList<AccountDocument> AccountDocuments, string RevisionKey,
        AnalyticsContext? Context = null);

    /// <summary>The quote's cache identity from its document ids and revisions alone (one small query; no result is loaded).</summary>
    public async Task<(string? RevisionKey, ApiResult? Error)> KeyAsync(Caller caller, string quoteId, CancellationToken cancellationToken)
    {
        if (!Roles.CanReview(caller.Role))
        {
            return (null, ApiResult.Error(403, "forbidden", "Quote analytics are for underwriting roles."));
        }

        var documents = await Records.DocumentsOfQuoteAsync(quoteId, cancellationToken).ConfigureAwait(false);
        if (documents.Count == 0)
        {
            return (null, ApiResult.Error(404, "not-found", $"No loss-run documents for quote '{quoteId}'."));
        }

        var context = ToAnalytics(await Records.GetQuoteContextAsync(quoteId, cancellationToken).ConfigureAwait(false));
        return (RevisionKey(documents, context), null);
    }

    /// <summary>Hash of the document ids and revisions and of the submission context (report 10 answer 1: snapshots key on context too).</summary>
    private static string RevisionKey(IEnumerable<QuoteDocument> documents, AnalyticsContext? context)
    {
        var text = string.Join(";", documents.OrderBy(d => d.DocumentId, StringComparer.Ordinal).Select(d => $"{d.DocumentId}:{d.Revision}"));
        if (context is not null)
        {
            text += "|" + AnalyticsJson.WriteInput(new AnalyticsInput([], context, []));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>The engine's context from a quote context: payroll in cents and FTE (whole, rounded) summed by policy year.</summary>
    public static AnalyticsContext? ToAnalytics(QuoteContext? q)
    {
        if (q is null)
        {
            return null;
        }

        static Dictionary<int, long>? ByYear(IReadOnlyList<PeriodExposure>? periods, decimal scale) => periods is { Count: > 0 }
            ? periods.GroupBy(p => p.EffectiveDate.Year).ToDictionary(g => g.Key, g => (long)Math.Round(g.Sum(p => p.Amount) * scale, MidpointRounding.AwayFromZero))
            : null;
        return new AnalyticsContext(q.QuoteId, null, ByYear(q.PayrollByPeriod, 100), ByYear(q.FteByPeriod, 1), q.LastDayWorked?.ToString("yyyy-MM-dd"));
    }

    public async Task<(Account? Account, ApiResult? Error)> LoadAsync(Caller caller, string quoteId, CancellationToken cancellationToken)
    {
        if (!Roles.CanReview(caller.Role))
        {
            return (null, ApiResult.Error(403, "forbidden", "Quote analytics are for underwriting roles."));
        }

        var current = await Records.DocumentsOfQuoteAsync(quoteId, cancellationToken).ConfigureAwait(false);
        var missing = current.Where(d => !DocumentCache.ContainsKey((d.DocumentId, d.Revision))).Select(d => d.DocumentId).ToList();
        if (missing.Count > 0)
        {
            if (DocumentCache.Count + missing.Count > DocumentCacheCapacity)
            {
                DocumentCache.Clear();
                missing = [.. current.Select(d => d.DocumentId)];
            }

            foreach (var loaded in await Records.QuoteResultsAsync(quoteId, cancellationToken, missing.Count == current.Count ? null : missing).ConfigureAwait(false))
            {
                DocumentCache[(loaded.Result.DocumentId, loaded.Result.Revision)] = loaded;
            }
        }

        var results = new List<DocumentResult>();
        var documents = new List<AccountDocument>();
        foreach (var (result, overrides) in current.Select(d => DocumentCache.GetValueOrDefault((d.DocumentId, d.Revision))).OfType<QuoteResult>())
        {
            results.Add(result);
            documents.Add(new AccountDocument(result.DocumentId, result.Document,
                [.. overrides.Select(o => new OverrideRecord(o.Id, o.DocumentId, o.FieldPath, o.OldValue, o.NewValue, o.Rationale, o.UserId, o.AtUtc))]));
        }

        if (results.Count == 0)
        {
            return (null, ApiResult.Error(404, "not-found", $"No loss-run documents for quote '{quoteId}'."));
        }

        var claims = results.Sum(r => r.Document.PolicyPeriods.Sum(p => p.Claims.Count));
        if (claims > MaxClaims)
        {
            return (null, ApiResult.Error(413, "too-many-claims", $"{claims} claims exceed the {MaxClaims}-claim account payload."));
        }

        var context = ToAnalytics(await Records.GetQuoteContextAsync(quoteId, cancellationToken).ConfigureAwait(false));
        return (new Account(quoteId, results, documents, RevisionKey(results.Select(r => new QuoteDocument(r.DocumentId, r.Revision)), context), context), null);
    }

    /// <summary>The engine input for the quote under a view.</summary>
    /// <remarks>What-if <paramref name="extras"/> override the stored quote context field by field.</remarks>
    public static AnalyticsInput Input(Account account, string view, AnalyticsContext? extras = null) =>
        AccountBuilder.Build(account.QuoteId, account.AccountDocuments, view, Merge(account.Context, extras));

    private static AnalyticsContext? Merge(AnalyticsContext? stored, AnalyticsContext? extras) =>
        stored is null ? extras : extras is null ? stored : new AnalyticsContext(stored.QuoteId, extras.ValuationDate ?? stored.ValuationDate,
            extras.PayrollCentsByYear ?? stored.PayrollCentsByYear, extras.FteByYear ?? stored.FteByYear, extras.LastDayWorked ?? stored.LastDayWorked);

    /// <summary>A cached baseline (L1, then L2) for a quote's revision key, without loading its documents; null on a miss.</summary>
    public async Task<(string Json, string Source)?> CachedBaselineAsync(string quoteId, string revisionKey, string view, CancellationToken cancellationToken)
    {
        var key = new FeatureSnapshotKey(quoteId, revisionKey, Catalog.Embedded.Version, view, "baseline");
        if (L1.TryGetValue(key, out var hit))
        {
            return (hit, "memory");
        }

        if (await Records.GetFeatureSnapshotAsync(key, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            Remember(key, stored.Json);
            return (stored.Json, "store");
        }

        return null;
    }

    /// <summary>The baseline snapshot JSON: L1, then L2 (SQL / Blob), then computed and stored.</summary>
    public async Task<(string Json, string Source)> BaselineAsync(Account account, string view, CancellationToken cancellationToken)
    {
        var key = new FeatureSnapshotKey(account.QuoteId, account.RevisionKey, Catalog.Embedded.Version, view, "baseline");
        if (await CachedBaselineAsync(account.QuoteId, account.RevisionKey, view, cancellationToken).ConfigureAwait(false) is { } cached)
        {
            return cached;
        }

        var input = Input(account, view);
        var snapshot = FeatureEngine.Compute(input, null, view);
        var json = snapshot.ToJson();
        await Records.SaveFeatureSnapshotAsync(new StoredFeatureSnapshot(key, snapshot.InputsHash, input.Claims.Count, json, runtime.Clock.GetUtcNow()), cancellationToken)
            .ConfigureAwait(false);
        Remember(key, json);
        return (json, "computed");
    }

    private static void Remember(FeatureSnapshotKey key, string json)
    {
        if (L1.Count >= L1Capacity)
        {
            L1.Clear();
        }

        L1[key] = json;
    }

    // ------------------------------------------------------------------ endpoints

    /// <summary><c>GET /quotes/{quoteId}/features?view=reported|adjusted</c>.</summary>
    public async Task<ApiResult> FeaturesAsync(Caller caller, string quoteId, string? view, CancellationToken cancellationToken = default)
    {
        if (ViewOf(view) is not { } v)
        {
            return ApiResult.Error(400, "bad-view", "view is 'reported' or 'adjusted'.");
        }

        // Cached path: one (id, revision) query, then L1 / L2 — documents are loaded only on a miss.
        var (revisionKey, keyError) = await KeyAsync(caller, quoteId, cancellationToken).ConfigureAwait(false);
        if (keyError is not null)
        {
            return keyError;
        }

        if (await CachedBaselineAsync(quoteId, revisionKey!, v, cancellationToken).ConfigureAwait(false) is { } cached)
        {
            return Raw(cached.Json) with { Headers = SnapshotHit };
        }

        var (account, error) = await LoadAsync(caller, quoteId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var (json, _) = await BaselineAsync(account!, v, cancellationToken).ConfigureAwait(false);
        return Raw(json) with { Headers = SnapshotMiss };
    }

    /// <summary>Whether a features read was served from a stored snapshot (12b: the load test reports p95 for each).</summary>
    public const string SnapshotHeader = "X-Feature-Snapshot";
    private static readonly IReadOnlyDictionary<string, string> SnapshotHit = new Dictionary<string, string> { [SnapshotHeader] = "hit" };
    private static readonly IReadOnlyDictionary<string, string> SnapshotMiss = new Dictionary<string, string> { [SnapshotHeader] = "miss" };

    /// <summary>
    /// <c>POST /quotes/{quoteId}/features/what-if</c>: body <c>{ "view", "scenario": {…}, "context": {…} }</c>. Returns the
    /// baseline, the scenario snapshot and the per-metric delta (server recompute, for parity and for the pricing memo).
    /// </summary>
    public async Task<ApiResult> WhatIfAsync(Caller caller, string quoteId, JsonElement body, CancellationToken cancellationToken = default)
    {
        var view = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("view", out var vv) ? ViewOf(vv.GetString()) : AccountBuilder.AsAdjusted;
        if (view is null)
        {
            return ApiResult.Error(400, "bad-view", "view is 'reported' or 'adjusted'.");
        }

        var (account, error) = await LoadAsync(caller, quoteId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var scenario = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("scenario", out var s) && s.ValueKind == JsonValueKind.Object
            ? AnalyticsJson.ReadScenario(s) : new Scenario();
        var extras = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.Object ? Context(c) : null;
        var input = Input(account!, view, extras);
        var baseline = FeatureEngine.Compute(input, null, view);
        var next = FeatureEngine.Compute(input, scenario, view);

        var w = new CanonicalWriter();
        w.StartObject().Name("quoteId").String(quoteId).Name("view").String(view).Name("scenarioHash").String(AnalyticsJson.ScenarioHash(scenario))
            .Name("baseline").Raw(baseline.ToJson()).Name("scenario").Raw(next.ToJson()).Name("deltas").StartArray();
        for (var i = 0; i < baseline.Metrics.Count; i++)
        {
            var (b, n) = (baseline.Metrics[i], next.Metrics[i]);
            w.StartObject().Name("name").String(b.Name).Name("unit").String(b.Unit)
                .Name("baseline").Scaled(b.Value, b.Scale).Name("scenario").Scaled(n.Value, n.Scale)
                .Name("delta").Scaled(b.Value is { } bv && n.Value is { } nv ? nv - bv : null, b.Scale).EndObject();
        }

        w.EndArray().EndObject();
        return Raw(w.ToString());
    }

    /// <summary><c>GET /quotes/{quoteId}/claims?view=…</c>: the engine input the client recomputes from, plus the baseline per-claim flags.</summary>
    public async Task<ApiResult> ClaimsAsync(Caller caller, string quoteId, string? view, CancellationToken cancellationToken = default)
    {
        if (ViewOf(view) is not { } v)
        {
            return ApiResult.Error(400, "bad-view", "view is 'reported' or 'adjusted'.");
        }

        var (account, error) = await LoadAsync(caller, quoteId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var (baseline, _) = await BaselineAsync(account!, v, cancellationToken).ConfigureAwait(false);
        var flags = JsonNode.Parse(baseline)!["perClaimFlags"]!.ToJsonString();
        var w = new CanonicalWriter();
        w.StartObject().Name("catalogVersion").String(Catalog.Embedded.Version).Name("view").String(v)
            .Name("input").Raw(AnalyticsJson.WriteInput(Input(account!, v))).Name("perClaimFlags").Raw(flags).EndObject();
        return Raw(w.ToString());
    }

    /// <summary><c>GET /catalog</c>.</summary>
    public static ApiResult CatalogJson() => Raw(Catalog.Embedded.ToJson());

    /// <summary>
    /// <c>GET /quotes/{quoteId}/quote-payload</c> (v2, supersedes the brief-07 per-document payload): both feature
    /// snapshots, per-period aggregates, canonical claims with flags, and a lineage summary (documents, valuation dates,
    /// format versions, extractors, overrides with rationale, review states).
    /// </summary>
    public async Task<ApiResult> QuotePayloadAsync(Caller caller, string quoteId, CancellationToken cancellationToken = default)
    {
        var (account, error) = await LoadAsync(caller, quoteId, cancellationToken).ConfigureAwait(false);
        return error ?? Raw((await PayloadAsync(account!, cancellationToken).ConfigureAwait(false)).ToJsonString());
    }

    public async Task<JsonObject> PayloadAsync(Account account, CancellationToken cancellationToken)
    {
        var (adjusted, _) = await BaselineAsync(account, AccountBuilder.AsAdjusted, cancellationToken).ConfigureAwait(false);
        var (reported, _) = await BaselineAsync(account, AccountBuilder.AsReported, cancellationToken).ConfigureAwait(false);
        var adjustedNode = JsonNode.Parse(adjusted)!.AsObject();
        var flags = adjustedNode["perClaimFlags"]!.AsArray().ToDictionary(f => f!["claimId"]!.GetValue<string>(), f => f!["flags"]!.DeepClone());

        var claims = new JsonArray();
        var extractors = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in account.Documents.OrderBy(d => d.DocumentId, StringComparer.Ordinal))
        {
            var doc = r.Document;
            for (var p = 0; p < doc.PolicyPeriods.Count; p++)
            {
                for (var c = 0; c < doc.PolicyPeriods[p].Claims.Count; c++)
                {
                    var id = $"{r.DocumentId}/{p}/{c}";
                    var node = JsonSerializer.SerializeToNode(doc.PolicyPeriods[p].Claims[c], CanonicalJson.Options)!.AsObject();
                    node.Insert(0, "id", id);
                    node.Insert(1, "policyNumber", doc.PolicyPeriods[p].PolicyNumber);
                    node["flags"] = flags.TryGetValue(id, out var f) ? f : new JsonArray();
                    claims.Add(node);
                }
            }

            foreach (var l in doc.Lineage is { } lineage ? lineage.Values : Enumerable.Empty<LineageRecord>())
            {
                var name = l.Extractor ?? "unknown";
                extractors[name] = extractors.GetValueOrDefault(name) + 1;
            }
        }

        var overrides = new JsonArray();
        foreach (var o in account.AccountDocuments.SelectMany(d => d.Overrides).OrderBy(o => o.AtUtc).ThenBy(o => o.Id, StringComparer.Ordinal))
        {
            overrides.Add(new JsonObject
            {
                ["id"] = o.Id, ["documentId"] = o.DocumentId, ["fieldPath"] = o.FieldPath, ["oldValue"] = o.OldValue, ["newValue"] = o.NewValue,
                ["rationale"] = o.Rationale, ["userId"] = o.UserId, ["atUtc"] = o.AtUtc?.ToString("O"),
            });
        }

        var pending = account.Documents.Count(d => d.ReviewState is "pending");
        return new JsonObject
        {
            ["payloadVersion"] = "2",
            ["quoteId"] = account.QuoteId,
            ["catalogVersion"] = Catalog.Embedded.Version,
            ["valuationDate"] = adjustedNode["valuationDate"]?.DeepClone(),
            ["generatedUtc"] = runtime.Clock.GetUtcNow().ToString("O"),
            ["documents"] = new JsonArray([.. account.Documents.OrderBy(d => d.DocumentId, StringComparer.Ordinal).Select(d => (JsonNode)new JsonObject
            {
                ["documentId"] = d.DocumentId, ["uploadId"] = d.UploadId, ["revision"] = d.Revision, ["carrierName"] = d.Document.CarrierName,
                ["insuredName"] = d.Document.InsuredName, ["valuationDate"] = d.Document.ValuationDate?.ToString("yyyy-MM-dd"), ["formatRef"] = d.FormatRef,
                ["routingTier"] = d.Routing?.Tier.ToString(), ["reviewState"] = d.ReviewState, ["claimCount"] = d.Document.PolicyPeriods.Sum(p => p.Claims.Count),
            })]),
            ["features"] = new JsonObject { ["adjusted"] = adjustedNode, ["reported"] = JsonNode.Parse(reported) },
            ["periods"] = adjustedNode["perPeriod"]!.DeepClone(),
            ["claims"] = claims,
            ["lineage"] = new JsonObject
            {
                ["documents"] = account.Documents.Count,
                ["pendingReview"] = pending,
                ["reviewRate"] = account.Documents.Count == 0 ? 0 : Math.Round((double)account.Documents.Count(d => d.Routing?.Tier.ToString() == "Review") / account.Documents.Count, 4),
                ["valuationDates"] = new JsonArray([.. account.Documents.Select(d => d.Document.ValuationDate?.ToString("yyyy-MM-dd")).OfType<string>().Distinct().Order().Select(v => (JsonNode)v)]),
                ["formatVersions"] = new JsonArray([.. account.Documents.Select(d => d.FormatRef).OfType<string>().Distinct().Order().Select(v => (JsonNode)v)]),
                ["extractors"] = new JsonObject(extractors.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
                ["overrides"] = overrides,
            },
        };
    }

    private static string? ViewOf(string? view) => view switch
    {
        null or "" or AccountBuilder.AsAdjusted => AccountBuilder.AsAdjusted,
        AccountBuilder.AsReported => AccountBuilder.AsReported,
        _ => null,
    };

    /// <summary>Exposures the documents do not carry, in dollars: <c>{ "payrollByYear": {"2023": 1200000}, "fteByYear": {...}, "lastDayWorked": "…" }</c>.</summary>
    private static AnalyticsContext Context(JsonElement c)
    {
        Dictionary<int, long>? Map(string name, long scale) => c.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.Object
            ? m.EnumerateObject().ToDictionary(p => int.Parse(p.Name, System.Globalization.CultureInfo.InvariantCulture), p => (long)Math.Round(p.Value.GetDecimal() * scale, MidpointRounding.AwayFromZero))
            : null;
        return new AnalyticsContext(null, c.TryGetProperty("valuationDate", out var v) ? v.GetString() : null, Map("payrollByYear", 100), Map("fteByYear", 1),
            c.TryGetProperty("lastDayWorked", out var l) ? l.GetString() : null);
    }

    private static ApiResult Raw(string json) => new(200, null, Encoding.UTF8.GetBytes(json), "application/json");
}
