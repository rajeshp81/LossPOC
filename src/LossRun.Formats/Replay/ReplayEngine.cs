using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LossRun.Contracts;
using LossRun.Rules;

namespace LossRun.Formats.Replay;

public sealed record ReplayStats(int TablesUsed, int ClaimRows, int SubtotalRows, int GrandTotalRows, int LineFallbackBlocks, int LineFallbackRows, int SkippedRows);

/// <summary>Output of a deterministic replay. Contains no clock or random values: same graph + spec → identical bytes.</summary>
public sealed class ReplayResult
{
    public string FormatRef { get; init; } = "";
    public string DocumentId { get; init; } = "";
    public string CatalogVersion { get; init; } = "";
    public LossRunDocument Document { get; init; } = new();

    /// <summary>Printed headers of used tables that the format neither maps nor ignores (drives ReplayWithDelta).</summary>
    public List<string> UnmappedHeaders { get; init; } = [];

    /// <summary>Values the format could not normalize or locate (e.g. an enum value missing from the glossary).</summary>
    public List<string> Issues { get; init; } = [];

    public IReadOnlyList<RuleOutcome> RuleOutcomes { get; init; } = [];
    public ReplayStats Stats { get; init; } = new(0, 0, 0, 0, 0, 0, 0);

    /// <summary>OCR-misread headers read as the spec source they nearly match ("Clalm No" → "Claim No"; scans only).</summary>
    public Dictionary<string, string> OcrHeaderMatches { get; init; } = [];

    /// <summary>
    /// Deterministic repairs of the table structure CU returned (brief 08c): a blank header cell read as the source its
    /// sibling tables print there, a total row whose money cells sit one column off read where it reconciles.
    /// </summary>
    public List<string> StructuralRepairs { get; init; } = [];

    /// <summary>A header was repaired (blank cell inferred or merged cell split): header drift it explains is not a new layout.</summary>
    public bool HeadersRepaired { get; init; }
    public double MinFieldConfidence { get; init; }
    public double MeanFieldConfidence { get; init; }

    /// <summary>Always 0: replay never calls a model (brief 05).</summary>
    public int ModelCalls { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, CanonicalJson.Options);
}

/// <summary>
/// Executes a CarrierFormat against a document graph with no model call: locates claim tables (or rebuilds them from
/// OCR lines when CU returned none for a block), maps columns through normalizers into canonical paths, applies derived
/// rules, records lineage (page+polygon or sheet+A1, formatId@version, extractor) and runs the rule catalog.
/// </summary>
public static partial class ReplayEngine
{
    private static readonly string[] MoneyRoots = ["indemnity.", "medical.", "expense.", "total."];

    public static ReplayResult Execute(DocumentGraph graph, CarrierFormat spec, RuleContext? context = null, Glossary? glossary = null, RuleEvaluator? rules = null,
        SubmissionContext? submission = null)
    {
        glossary ??= CanonicalData.Glossary;
        rules ??= RuleEvaluator.Default;
        var run = new Run(graph, spec, glossary, submission);
        run.Build();

        var document = TypedDocument(run);
        document.Lineage = run.Lineage;
        var evaluation = rules.Evaluate(document, context);
        var confidences = run.Lineage.Values.Select(l => l.Confidence ?? 1.0).ToList();

        return new ReplayResult
        {
            FormatRef = spec.Ref,
            DocumentId = graph.DocumentId,
            CatalogVersion = evaluation.CatalogVersion,
            Document = document,
            UnmappedHeaders = run.Unmapped,
            OcrHeaderMatches = run.OcrHeaderMatches,
            StructuralRepairs = run.StructuralRepairs,
            HeadersRepaired = run.HeadersRepaired,
            Issues = run.Issues,
            RuleOutcomes = evaluation.Outcomes,
            Stats = run.Stats(),
            MinFieldConfidence = confidences.Count == 0 ? 0 : Math.Round(confidences.Min(), 4),
            MeanFieldConfidence = confidences.Count == 0 ? 0 : Math.Round(confidences.Average(), 4),
            ModelCalls = 0,
        };
    }

    /// <summary>
    /// Deserializes the replayed document. A value whose type does not fit its canonical field (e.g. a date read with
    /// a text normalizer) is dropped and reported as an issue naming the field, instead of failing the whole replay
    /// (brief 08: learned candidates did this, and the bare serializer message gave the model nothing to fix).
    /// </summary>
    private static LossRunDocument TypedDocument(Run run)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return CanonicalJson.Deserialize(run.Document.ToJsonString(CanonicalJson.Options));
            }
            catch (JsonException e) when (e.Path is { Length: > 2 } path && attempt < 50)
            {
                if (path.Contains(".claims[", StringComparison.Ordinal))
                {
                    // A column of wrong-typed values fails on every row: clean each claim once (linear), not one row per
                    // full re-parse (08b: a 60-row CSV with an unconvertible claimType exceeded the retry cap and crashed).
                    CleanClaims(run);
                    continue;
                }

                Drop(run, path[2..]);
            }
        }
    }

    private static void Drop(Run run, string lineagePath)
    {
        var value = RemovePath(run.Document, lineagePath);
        run.Lineage.Remove(lineagePath);
        run.Issues.Add($"{lineagePath}: value {value?.ToJsonString() ?? "?"} does not fit the canonical field's type (check the normalizer: dates need 'date', amounts 'currency', counts 'integer', enums a glossary value, WCIO codes 'code' into <field>.code)");
    }

    private static void CleanClaims(Run run)
    {
        var periods = run.Document["policyPeriods"] as JsonArray ?? [];
        for (var p = 0; p < periods.Count; p++)
        {
            var claims = periods[p]?["claims"] as JsonArray ?? [];
            for (var c = 0; c < claims.Count; c++)
            {
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        _ = claims[c]!.Deserialize<Claim>(CanonicalJson.Options);
                        break;
                    }
                    catch (JsonException e) when (e.Path is { Length: > 2 } inner)
                    {
                        Drop(run, $"policyPeriods[{p}].claims[{c}].{inner[2..]}");
                    }
                }
            }
        }
    }

    /// <summary>Removes the node at a serializer path such as <c>policyPeriods[0].claims[3].dateClosed</c>; returns it.</summary>
    private static JsonNode? RemovePath(JsonObject root, string path)
    {
        JsonNode? node = root;
        var parts = path.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i].Split('[')[0];
            var indexes = parts[i].Split('[').Skip(1).Select(x => int.Parse(x.TrimEnd(']'), CultureInfo.InvariantCulture)).ToList();
            if (i == parts.Length - 1 && indexes.Count == 0)
            {
                var parent = (JsonObject)node!;
                var removed = parent[name];
                parent.Remove(name);
                return removed;
            }

            node = (node as JsonObject)?[name];
            foreach (var index in indexes)
            {
                node = (node as JsonArray)?[index];
            }
        }

        throw new JsonException($"Cannot remove {path}.");
    }

    private sealed class Block
    {
        public GraphParagraph? Anchor { get; init; }
        public Match? AnchorMatch { get; init; }
        public List<GraphTable> Tables { get; } = [];
        public List<SourceRow> Rows { get; } = [];
    }

    private sealed class PeriodBuild
    {
        public JsonObject Node { get; } = [];
        public List<JsonObject> Claims { get; } = [];
        public JsonObject? Subtotals { get; set; }
        public int Index { get; init; }
        public string? Key { get; init; }
    }

    private sealed partial class Run(DocumentGraph graph, CarrierFormat spec, Glossary glossary, SubmissionContext? submission)
    {
        private readonly List<PeriodBuild> _periods = [];
        private readonly Dictionary<int, List<GraphWord>> _wordsByPage = graph.Words.GroupBy(w => w.Page).ToDictionary(g => g.Key, g => g.ToList());
        private readonly HashSet<string> _sources = spec.ColumnMap.Select(c => Key(c.Source)).ToHashSet(StringComparer.Ordinal);
        private readonly HashSet<string> _ignored = spec.IgnoredHeaders.Select(Key).ToHashSet(StringComparer.Ordinal);
        private readonly Dictionary<string, string?[]> _columnKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<int, string[]>> _splits = new(StringComparer.Ordinal);
        private readonly bool _scanned = OcrHeaders.IsScanned(graph);
        private JsonObject? _reportTotals;
        private readonly List<(SourceRow Row, PeriodBuild? Period, string BasePath, JsonObject Totals)> _totalsRows = [];
        private int _tablesUsed, _claimRows, _subtotalRows, _grandRows, _fallbackBlocks, _fallbackRows, _skipped;

        public JsonObject Document { get; } = [];
        public Dictionary<string, LineageRecord> Lineage { get; } = new(StringComparer.Ordinal);
        public List<string> Unmapped { get; } = [];
        public Dictionary<string, string> OcrHeaderMatches { get; } = new(StringComparer.Ordinal);
        public List<string> StructuralRepairs { get; } = [];
        public bool HeadersRepaired { get; private set; }
        public List<string> Issues { get; } = [];

        public ReplayStats Stats() => new(_tablesUsed, _claimRows, _subtotalRows, _grandRows, _fallbackBlocks, _fallbackRows, _skipped);

        public void Build()
        {
            Document["schemaVersion"] = CanonicalData.SchemaVersion;
            Document["documentId"] = graph.DocumentId;
            DocumentFields();

            var blocks = spec.FileKind == "spreadsheet" ? SpreadsheetBlocks() : PdfBlocks();
            foreach (var block in blocks)
            {
                PeriodBuild? blockPeriod = block.AnchorMatch is null ? null : AnchorPeriod(block);
                foreach (var row in block.Rows)
                {
                    var kind = spec.TableLocator.RowKinds.FirstOrDefault(k => Regex.IsMatch(row.Text, k.Regex));
                    switch (kind?.Kind)
                    {
                        case "subtotal":
                            _subtotalRows++;
                            if (blockPeriod is not null)
                            {
                                blockPeriod.Subtotals = TotalsRow(row, kind, $"policyPeriods[{blockPeriod.Index}].subtotals");
                                _totalsRows.Add((row, blockPeriod, $"policyPeriods[{blockPeriod.Index}].subtotals", blockPeriod.Subtotals));
                            }

                            continue;
                        case "grandTotal":
                            _grandRows++;
                            _reportTotals = TotalsRow(row, kind, "reportTotals");
                            _totalsRows.Add((row, null, "reportTotals", _reportTotals));
                            continue;
                        case "skip":
                            _skipped++;
                            continue;
                    }

                    var period = blockPeriod ?? ColumnPeriod(row);
                    if (period is null)
                    {
                        _skipped++;
                        continue;
                    }

                    ClaimRow(row, period);
                }
            }

            if (spec.Periods.Lookup is not null)
            {
                ApplyLookup(spec.Periods.Lookup);
            }

            foreach (var totals in _totalsRows)
            {
                RealignTotals(totals.Row, totals.Period, totals.BasePath, totals.Totals);
            }

            ApplySubmissionContext();

            var periods = new JsonArray();
            foreach (var period in _periods)
            {
                var claims = new JsonArray();
                foreach (var claim in period.Claims)
                {
                    claims.Add(claim);
                }

                period.Node["detailLevel"] = period.Claims.Count > 0 ? "claims" : "summaryOnly";
                SetLineage($"policyPeriods[{period.Index}].detailLevel", null, "spec", $"{period.Claims.Count} claim row(s) read", 1.0);
                period.Node["claims"] = claims;
                if (period.Subtotals is not null)
                {
                    Derive(period.Subtotals, $"policyPeriods[{period.Index}].subtotals", "totals");
                    period.Node["subtotals"] = period.Subtotals;
                }

                periods.Add(period.Node);
            }

            Document["policyPeriods"] = periods;
            if (_reportTotals is not null)
            {
                Derive(_reportTotals, "reportTotals", "totals");
                Document["reportTotals"] = _reportTotals;
            }
        }

        // ------------------------------------------------------------------ document-level fields

        private void DocumentFields()
        {
            Document["noLossesStatement"] = false;
            Document["expenseTreatment"] = "unknown";
            foreach (var field in spec.DocumentFields)
            {
                var path = Strip(field.Target, "document.");
                if (path == "carrierName" && field.Locator.Type == "const" && submission?.CarrierHint is { Length: > 0 } hint)
                {
                    // Letterhead-less exports: the submission's carrier wins over the format's default (brief 05 Answers 3).
                    Document["carrierName"] = hint;
                    SetLineage(path, null, "context", "submission context carrierHint", 1.0);
                    continue;
                }

                var (value, source, extractor) = Locate(field);
                if (value is null)
                {
                    Issues.Add($"document field {path}: not found ({field.Locator.Type})");
                    continue;
                }

                var normalized = field.Locator.Type is "const" or "regexPresent" ? value : ValueNormalizer.Normalize(field.Normalizer, value.GetValue<string>(), glossary);
                if (normalized is null)
                {
                    Issues.Add($"document field {path}: could not normalize '{value}'");
                    continue;
                }

                Set(Document, path, normalized);
                SetLineage(path, source, extractor, field.Locator.Type == "const" ? field.Reason : source?.Text, source?.Confidence ?? 1.0);
            }

            if (!Lineage.ContainsKey("noLossesStatement"))
            {
                SetLineage("noLossesStatement", null, "spec", "no 'no losses' locator matched (default false)", 1.0);
            }

            if (!Lineage.ContainsKey("expenseTreatment"))
            {
                SetLineage("expenseTreatment", null, "spec", "format does not declare expense treatment (default unknown)", 1.0);
            }
        }

        private (JsonNode? Value, SourceCell? Source, string Extractor) Locate(DocumentFieldSpec field)
        {
            var locator = field.Locator;
            switch (locator.Type)
            {
                case "const":
                    return (locator.Value is { } v ? JsonNode.Parse(v.GetRawText()) : null, null, "spec");
                case "paragraphRole":
                    var paragraph = graph.Paragraphs.FirstOrDefault(p => p.Role == locator.Role);
                    return paragraph is null ? (null, null, "replay") : (JsonValue.Create(paragraph.Text), FromParagraph(paragraph, paragraph.Text), "replay");
                case "regex":
                case "regexPresent":
                    foreach (var (text, source) in Texts())
                    {
                        var m = Regex.Match(text, locator.Pattern!);
                        if (m.Success)
                        {
                            return locator.Type == "regexPresent"
                                ? (JsonValue.Create(true), source with { Text = m.Value }, "replay")
                                : (JsonValue.Create(m.Groups["value"].Value), source with { Text = m.Groups["value"].Value }, "replay");
                        }
                    }

                    return locator.Type == "regexPresent" ? (JsonValue.Create(false), null, "spec") : (null, null, "replay");
                case "cell":
                    var cell = graph.Cells.FirstOrDefault(c => SameSheet(c.Sheet, locator.Sheet) && c.A1 == locator.A1);
                    return cell is null ? (null, null, "replay") : (JsonValue.Create(Value(cell)), FromCell(cell), "replay");
                case "labelRight":
                    var label = graph.Cells.FirstOrDefault(c => SameSheet(c.Sheet, locator.Sheet) && Key(c.RawValue) == Key(locator.Label!));
                    var right = label is null ? null : graph.Cells.FirstOrDefault(c => c.Sheet == label.Sheet && c.Row == label.Row && c.Column == label.Column + 1);
                    return right is null ? (null, null, "replay") : (JsonValue.Create(Value(right)), FromCell(right), "replay");
                default:
                    throw new InvalidOperationException($"Unknown locator '{locator.Type}'.");
            }
        }

        /// <summary>Searchable texts in reading order: paragraphs (PDF) or cells (spreadsheet).</summary>
        private IEnumerable<(string Text, SourceCell Source)> Texts() =>
            spec.FileKind == "spreadsheet"
                ? graph.Cells.OrderBy(c => c.Page).ThenBy(c => c.Row).ThenBy(c => c.Column).Select(c => (c.RawValue, FromCell(c)))
                : graph.Paragraphs.OrderBy(p => p.Page).ThenBy(p => p.SpanOffset ?? 0).Select(p => (p.Text, FromParagraph(p, p.Text)));

        // ------------------------------------------------------------------ blocks and rows

        private List<Block> PdfBlocks()
        {
            var tables = graph.Tables.Where(Qualifies).ToList();
            _tablesUsed = tables.Count;
            CollectUnmapped(tables);

            var blocks = new List<Block>();
            if (spec.TableLocator.BlockAnchor is { } anchorPattern)
            {
                foreach (var paragraph in graph.Paragraphs.OrderBy(p => p.Page).ThenBy(p => Top(p.Polygon)))
                {
                    var m = Regex.Match(paragraph.Text, anchorPattern);
                    if (m.Success)
                    {
                        blocks.Add(new Block { Anchor = paragraph, AnchorMatch = m });
                    }
                }
            }

            if (blocks.Count == 0)
            {
                blocks.Add(new Block());
            }

            foreach (var table in tables)
            {
                var owner = blocks.LastOrDefault(b => b.Anchor is null || b.Anchor.Page < table.Page || (b.Anchor.Page == table.Page && Top(b.Anchor.Polygon) < Top(table.Polygon)))
                    ?? blocks[0];
                owner.Tables.Add(table);
            }

            for (var i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                foreach (var table in block.Tables)
                {
                    block.Rows.AddRange(TableRows(table));
                }

                if (block.Tables.Count == 0 && block.Anchor is { } anchor && spec.TableLocator.LineFallback is { Enabled: true } fallback)
                {
                    var page = graph.Pages.First(p => p.Number == anchor.Page);
                    var next = i + 1 < blocks.Count && blocks[i + 1].Anchor is { } n && n.Page == anchor.Page ? n.Polygon : null;
                    // Words inside a table CU did return (assigned to another block) are not re-read as lines (brief 08: a rotated
                    // multi-page scan read 65 rows for 47 claims, duplicate claim numbers).
                    var tableBoxes = graph.Tables.Where(t => t.Page == anchor.Page && t.Polygon is { Count: >= 8 }).Select(t => Geometry.Box(t.Polygon!)).ToList();
                    var free = (_wordsByPage.GetValueOrDefault(anchor.Page) ?? []).Where(w => w.Polygon is not { Count: >= 8 } || !tableBoxes.Any(b =>
                    {
                        var box = Geometry.Box(w.Polygon);
                        var (cx, cy) = ((box.MinX + box.MaxX) / 2, (box.MinY + box.MaxY) / 2);
                        return cx >= b.MinX && cx <= b.MaxX && cy >= b.MinY && cy <= b.MaxY;
                    })).ToList();
                    var rows = anchor.Polygon is null ? [] : LineFallbackReader.Read(page, free, anchor.Polygon, next,
                        spec.ColumnMap.Select(c => c.Source).Distinct(StringComparer.Ordinal).ToList(), fallback);
                    if (rows.Count > 0)
                    {
                        _fallbackBlocks++;
                        _fallbackRows += rows.Count;
                        block.Rows.AddRange(rows);
                    }
                }
            }

            return blocks;
        }

        private List<Block> SpreadsheetBlocks()
        {
            var tables = graph.Tables.Where(t => (spec.TableLocator.Sheet is null || SameSheet(t.SheetName, spec.TableLocator.Sheet)) && Qualifies(t)).ToList();
            _tablesUsed = tables.Count;
            CollectUnmapped(tables);
            var block = new Block();
            foreach (var table in tables)
            {
                block.Rows.AddRange(TableRows(table));
            }

            return [block];
        }

        private bool Qualifies(GraphTable table)
        {
            var headers = ColumnKeys(table).OfType<string>().Concat(_splits.GetValueOrDefault(table.Id)?.Values.SelectMany(k => k) ?? []).ToHashSet(StringComparer.Ordinal);
            return _sources.Count > 0 && (double)_sources.Count(headers.Contains) / _sources.Count >= spec.TableLocator.HeaderMatchMin;
        }

        /// <summary>Per column: the source (or ignored header) it is read as; exact, or an OCR near-miss on scans (<see cref="OcrHeaders"/>).</summary>
        private string?[] ColumnKeys(GraphTable table)
        {
            if (!_columnKeys.TryGetValue(table.Id, out var keys))
            {
                var printed = table.HeaderTexts.Select(Key).ToList();
                keys = _columnKeys[table.Id] = OcrHeaders.Resolve(printed, _sources.Concat(_ignored).ToHashSet(StringComparer.Ordinal), _scanned);
                for (var i = 0; i < keys.Length; i++)
                {
                    if (keys[i] is { } key && key != printed[i])
                    {
                        OcrHeaderMatches.TryAdd(table.HeaderTexts[i], spec.ColumnMap.FirstOrDefault(c => Key(c.Source) == key)?.Source ?? key);
                    }
                }

                SplitMergedHeaders(table, keys);
                InferBlankHeaders(table, keys);
            }

            return keys;
        }

        /// <summary>
        /// Two printed headers CU returned as one cell, one per line (08c corpus v2: "Reported\nStatus" on a 300 dpi c1 scan,
        /// with every body cell "10/01/2022\nClosed"; the column went unmapped, a delta and a 5-iteration learn followed).
        /// When each line of an unresolved header is a spec source the table does not otherwise read, the column is read as
        /// those sources in order, each body cell split the same way (<see cref="TableRows"/>). No model call.
        /// </summary>
        private void SplitMergedHeaders(GraphTable table, string?[] keys)
        {
            var sources = _sources.Concat(_ignored).ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < keys.Length; i++)
            {
                var lines = table.HeaderTexts[i].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (keys[i] is not null || lines.Length < 2)
                {
                    continue;
                }

                var parts = OcrHeaders.Resolve([.. lines.Select(Key)], sources, _scanned);
                if (parts.Any(p => p is null) || parts.Distinct(StringComparer.Ordinal).Count() != parts.Length || parts.Any(p => keys.Contains(p)))
                {
                    continue;
                }

                if (!_splits.TryGetValue(table.Id, out var split))
                {
                    _splits[table.Id] = split = [];
                }

                split[i] = parts!;
                keys[i] = parts[0];
                HeadersRepaired = true;
                StructuralRepairs.Add($"merged header in {table.Id} column {i + 1} split into {string.Join(" | ", parts.Select(p => $"\"{SourceName(p!)}\""))}");
            }
        }

        /// <summary>
        /// A header cell CU returned blank (08b corpus v2: "Med. Pd" missing from the first table of c2-003 and c2-011
        /// natives — the column was dropped, its period's subtotal could not tie, and the document went to Review). The
        /// blank column is read as the source a sibling table of the same document prints at that position, when the
        /// sibling's other headers agree; failing that, as the one source the table lacks when exactly one column is
        /// blank and the source sits there in the spec's column order. Never a source the table already reads.
        /// </summary>
        private void InferBlankHeaders(GraphTable table, string?[] keys)
        {
            var blanks = Enumerable.Range(0, keys.Length).Where(i => keys[i] is null && table.HeaderTexts[i].Trim().Length == 0).ToList();
            foreach (var column in blanks)
            {
                var sibling = SiblingHeader(table, keys, column);
                var inferred = sibling ?? (blanks.Count == 1 ? GapHeader(keys, column) : null);
                if (inferred is not null && !keys.Contains(inferred))
                {
                    keys[column] = inferred;
                    HeadersRepaired = true;
                    StructuralRepairs.Add($"blank header in {table.Id} column {column + 1} read as \"{SourceName(inferred)}\" ({(sibling is null ? "the one source the table lacks" : "as a sibling table prints it")})");
                }
            }
        }

        private string? SiblingHeader(GraphTable table, string?[] keys, int column)
        {
            var sources = _sources.Concat(_ignored).ToHashSet(StringComparer.Ordinal);
            var found = graph.Tables
                .Where(t => t.Id != table.Id && t.SheetName == table.SheetName && t.HeaderTexts.Count == keys.Length)
                .Select(t => OcrHeaders.Resolve(t.HeaderTexts.Select(Key).ToList(), sources, _scanned))
                .Where(s => s[column] is { } k && _sources.Contains(k)
                    && Enumerable.Range(0, keys.Length).All(j => j == column || keys[j] is null || s[j] is null || keys[j] == s[j])
                    && Enumerable.Range(0, keys.Length).Count(j => j != column && keys[j] is not null && keys[j] == s[j]) >= Math.Max(2, keys.Count(k => k is not null) - 1))
                .Select(s => s[column]!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return found.Count == 1 ? found[0] : null;
        }

        private string? GapHeader(string?[] keys, int column)
        {
            var order = spec.ColumnMap.Select(c => Key(c.Source)).Distinct(StringComparer.Ordinal).ToList();
            var missing = order.Where(s => !keys.Contains(s)).ToList();
            if (missing.Count != 1)
            {
                return null;
            }

            var position = order.IndexOf(missing[0]);
            var left = keys.Take(column).LastOrDefault(k => k is not null && order.Contains(k));
            var right = keys.Skip(column + 1).FirstOrDefault(k => k is not null && order.Contains(k));
            return (left is null || order.IndexOf(left) < position) && (right is null || order.IndexOf(right) > position) ? missing[0] : null;
        }

        private string SourceName(string key) => spec.ColumnMap.FirstOrDefault(c => Key(c.Source) == key)?.Source ?? key;

        private void CollectUnmapped(IEnumerable<GraphTable> tables)
        {
            foreach (var table in tables)
            {
                var keys = ColumnKeys(table);
                for (var i = 0; i < table.HeaderTexts.Count; i++)
                {
                    var header = table.HeaderTexts[i];
                    if (header.Trim().Length > 0 && keys[i] is null && !Unmapped.Contains(header))
                    {
                        Unmapped.Add(header);
                    }
                }
            }
        }

        private IEnumerable<SourceRow> TableRows(GraphTable table)
        {
            var cells = graph.Cells.Where(c => c.TableId == table.Id && (table.SheetName is null || c.Sheet == table.SheetName)).ToList();
            if (cells.Count == 0)
            {
                yield break;
            }

            var top = cells.Min(c => c.Row);
            var left = table.SheetName is null ? 0 : cells.Min(c => c.Column);
            var headerRows = table.HeaderRows.Select(r => r + (table.SheetName is null ? 0 : top)).ToHashSet();
            foreach (var group in cells.Where(c => !headerRows.Contains(c.Row)).GroupBy(c => c.Row).OrderBy(g => g.Key))
            {
                var ordered = group.OrderBy(c => c.Column).Where(c => c.RawValue.Trim().Length > 0).ToList();
                if (ordered.Count == 0)
                {
                    continue;
                }

                var sourceCells = ordered.Select(c => (Cell: c, Source: FromCell(c))).ToList();
                var keys = ColumnKeys(table);
                var row = new SourceRow { Text = string.Join(" ", ordered.Select(c => c.RawValue.Trim())), Label = sourceCells[0].Source, Origin = table.Id, Keys = keys };
                var split = _splits.GetValueOrDefault(table.Id);
                foreach (var (cell, source) in sourceCells)
                {
                    var index = cell.Column - left;
                    if (split?.GetValueOrDefault(index) is { } parts)
                    {
                        var values = source.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                        if (values.Length == parts.Length)
                        {
                            for (var k = 0; k < parts.Length; k++)
                            {
                                row.Cells.TryAdd(parts[k], source with { Text = values[k] });
                            }
                        }
                        else
                        {
                            Issues.Add($"{table.Id} row {cell.Row}: merged cell '{source.Text.Replace('\n', ' ')}' has {values.Length} line(s) for {parts.Length} merged header(s); not split");
                        }

                        row.Columns.Add((index, source));
                        continue;
                    }

                    row.Columns.Add((index, source));
                    if (index >= 0 && index < table.HeaderTexts.Count && (keys[index] is not null || table.HeaderTexts[index].Trim().Length > 0))
                    {
                        row.Cells.TryAdd(keys[index] ?? Key(table.HeaderTexts[index]), source);
                    }
                }

                yield return row;
            }
        }

        // ------------------------------------------------------------------ periods

        private PeriodBuild AnchorPeriod(Block block)
        {
            var m = block.AnchorMatch!;
            var period = NewPeriod(m.Groups["policyNumber"].Value);
            var source = FromParagraph(block.Anchor!, block.Anchor!.Text);
            SetPeriodField(period, "policyNumber", JsonValue.Create(m.Groups["policyNumber"].Value), source with { Text = m.Groups["policyNumber"].Value });
            SetPeriodDate(period, "effectiveDate", m.Groups["effectiveDate"].Value, source, inclusiveEnd: false);
            SetPeriodDate(period, "expirationDate", m.Groups["expirationDate"].Value, source, inclusiveEnd: spec.PeriodBoundaries.ExpirationInclusive);
            return period;
        }

        private PeriodBuild? ColumnPeriod(SourceRow row)
        {
            if (spec.Periods.Source != "column" || spec.Periods.Column is null || !row.Cells.TryGetValue(Key(spec.Periods.Column), out var cell))
            {
                return _periods.Count > 0 ? _periods[^1] : NewPeriod(null);
            }

            var policy = cell.Text.Trim();
            var existing = _periods.FirstOrDefault(p => p.Key == policy);
            if (existing is not null)
            {
                return existing;
            }

            var period = NewPeriod(policy);
            SetPeriodField(period, "policyNumber", JsonValue.Create(policy), cell);
            return period;
        }

        private PeriodBuild NewPeriod(string? key)
        {
            var period = new PeriodBuild { Index = _periods.Count, Key = key };
            _periods.Add(period);
            return period;
        }

        private void SetPeriodField(PeriodBuild period, string field, JsonNode value, SourceCell source)
        {
            period.Node[field] = value;
            SetLineage($"policyPeriods[{period.Index}].{field}", source, "replay", source.Text, source.Confidence);
        }

        private void SetPeriodDate(PeriodBuild period, string field, string raw, SourceCell source, bool inclusiveEnd)
        {
            if (CanonicalComparer.NormalizeDate(raw) is not { } date)
            {
                Issues.Add($"policyPeriods[{period.Index}].{field}: could not parse '{raw}'");
                return;
            }

            var value = inclusiveEnd ? date.AddDays(1) : date;
            SetPeriodField(period, field, JsonValue.Create(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), source with { Text = raw });
        }

        /// <summary>
        /// A CSV has one "sheet" named after its file, so a spec learned from one export must not pin that name (eval run:
        /// every later CSV of the carrier read 0 rows). For CSV any sheet reference means the only sheet.
        /// </summary>
        private bool SameSheet(string? actual, string? wanted) => graph.SourceFile.Kind == FileKind.Csv || actual == wanted;

        private void ApplyLookup(PeriodLookup lookup)
        {
            var table = graph.Tables.FirstOrDefault(t => SameSheet(t.SheetName, lookup.Sheet) && t.HeaderTexts.Any(h => Key(h) == Key(lookup.KeyHeader)));
            if (table is null)
            {
                Issues.Add($"period lookup: no table on sheet '{lookup.Sheet}' with header '{lookup.KeyHeader}'");
                return;
            }

            foreach (var row in TableRows(table))
            {
                if (!row.Cells.TryGetValue(Key(lookup.KeyHeader), out var keyCell))
                {
                    continue;
                }

                var period = _periods.FirstOrDefault(p => p.Key == keyCell.Text.Trim());
                if (period is null)
                {
                    period = NewPeriod(keyCell.Text.Trim());
                    SetPeriodField(period, "policyNumber", JsonValue.Create(keyCell.Text.Trim()), keyCell);
                }

                if (lookup.RangeHeader is not null && lookup.RangeRegex is not null && row.Cells.TryGetValue(Key(lookup.RangeHeader), out var range)
                    && Regex.Match(range.Text, lookup.RangeRegex) is { Success: true } m)
                {
                    SetPeriodDate(period, "effectiveDate", m.Groups["effectiveDate"].Value, range, inclusiveEnd: false);
                    SetPeriodDate(period, "expirationDate", m.Groups["expirationDate"].Value, range, inclusiveEnd: spec.PeriodBoundaries.ExpirationInclusive);
                }

                if (lookup.EffectiveHeader is not null && row.Cells.TryGetValue(Key(lookup.EffectiveHeader), out var effective))
                {
                    SetPeriodDate(period, "effectiveDate", effective.Text, effective, inclusiveEnd: false);
                }

                if (lookup.ExpirationHeader is not null && row.Cells.TryGetValue(Key(lookup.ExpirationHeader), out var expiration))
                {
                    SetPeriodDate(period, "expirationDate", expiration.Text, expiration, inclusiveEnd: spec.PeriodBoundaries.ExpirationInclusive);
                }

                foreach (var (header, target) in lookup.Subtotals.OrderBy(s => s.Key, StringComparer.Ordinal))
                {
                    if (!row.Cells.TryGetValue(Key(header), out var cell))
                    {
                        continue;
                    }

                    var normalizer = new NormalizerSpec { Type = target.EndsWith("Count", StringComparison.Ordinal) ? "integer" : "currency" };
                    if (ValueNormalizer.Normalize(normalizer, cell.Text, glossary) is { } value)
                    {
                        period.Subtotals ??= [];
                        Set(period.Subtotals, target, value);
                        SetLineage($"policyPeriods[{period.Index}].subtotals.{target}", cell, "replay", cell.Text, cell.Confidence);
                    }
                }
            }
        }

        /// <summary>
        /// Values the document does not print but the submission states (06b Answers 1): valuation date and policy dates.
        /// Never overrides a printed value; lineage extractor <c>context</c>.
        /// </summary>
        private void ApplySubmissionContext()
        {
            if (submission is null)
            {
                return;
            }

            if (Document["valuationDate"] is null && submission.ValuationDate is { } valuation)
            {
                Document["valuationDate"] = valuation.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                SetLineage("valuationDate", null, "context", "submission context valuationDate", 1.0);
            }

            foreach (var period in _periods)
            {
                var number = period.Node["policyNumber"]?.GetValue<string>();
                var stated = number is null ? null : submission.PolicyPeriods?.FirstOrDefault(p => Key(p.PolicyNumber) == Key(number));
                if (stated is null)
                {
                    continue;
                }

                foreach (var (field, value) in new[] { ("effectiveDate", stated.EffectiveDate), ("expirationDate", stated.ExpirationDate) })
                {
                    if (period.Node[field] is null && value is { } date)
                    {
                        period.Node[field] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        SetLineage($"policyPeriods[{period.Index}].{field}", null, "context", $"submission context policy {stated.PolicyNumber}", 1.0);
                    }
                }
            }
        }

        // ------------------------------------------------------------------ claim and totals rows

        private void ClaimRow(SourceRow row, PeriodBuild period)
        {
            var claim = new JsonObject();
            var claimIndex = period.Claims.Count;
            var basePath = $"policyPeriods[{period.Index}].claims[{claimIndex}]";
            var any = false;
            foreach (var column in spec.ColumnMap.Where(c => c.Target.StartsWith("claim.", StringComparison.Ordinal)))
            {
                if (!row.Cells.TryGetValue(Key(column.Source), out var cell) || column.NullWhen.Contains(cell.Text.Trim()))
                {
                    continue;
                }

                var path = Strip(column.Target, "claim.");
                var value = ValueNormalizer.Normalize(column.Normalizer, cell.Text, glossary);
                if (value is null)
                {
                    Issues.Add($"{basePath}.{path}: could not normalize '{cell.Text}' ({column.Normalizer.Type})");
                    continue;
                }

                Set(claim, path, value);
                SetLineage($"{basePath}.{path}", cell, "replay", cell.Text, cell.Confidence);
                any = true;
            }

            if (!any)
            {
                _skipped++;
                return;
            }

            RowLevelValues(row, period);

            Derive(claim, basePath, "claim");
            period.Claims.Add(claim);
            _claimRows++;
        }

        /// <summary>
        /// Exports repeat period and document values on every row ("Pol Eff", "Valuation Date"). Column-map targets
        /// <c>period.effectiveDate|expirationDate</c> fill the row's period, and <c>document.*</c> fills the document,
        /// from the first row that has them (brief 08: the CSV carrier could not otherwise be learned).
        /// </summary>
        private void RowLevelValues(SourceRow row, PeriodBuild period)
        {
            foreach (var column in spec.ColumnMap.Where(c => c.Target.StartsWith("period.", StringComparison.Ordinal) || c.Target.StartsWith("document.", StringComparison.Ordinal)))
            {
                if (!row.Cells.TryGetValue(Key(column.Source), out var cell) || cell.Text.Trim().Length == 0 || column.NullWhen.Contains(cell.Text.Trim()))
                {
                    continue;
                }

                var isPeriod = column.Target.StartsWith("period.", StringComparison.Ordinal);
                var field = Strip(column.Target, isPeriod ? "period." : "document.");
                if (field == "policyNumber" || (isPeriod ? period.Node[field] : Document[field]) is not null)
                {
                    continue;
                }

                var value = ValueNormalizer.Normalize(column.Normalizer, cell.Text, glossary);
                if (value is null)
                {
                    Issues.Add($"{column.Target}: could not normalize '{cell.Text}' ({column.Normalizer.Type})");
                    continue;
                }

                if (isPeriod)
                {
                    var date = CanonicalComparer.NormalizeDate(cell.Text);
                    var adjusted = field == "expirationDate" && spec.PeriodBoundaries.ExpirationInclusive && date is { } d
                        ? JsonValue.Create(d.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) : value;
                    period.Node[field] = adjusted;
                    SetLineage($"policyPeriods[{period.Index}].{field}", cell, "replay", cell.Text, cell.Confidence);
                }
                else
                {
                    Document[field] = value;
                    SetLineage(field, cell, "replay", cell.Text, cell.Confidence);
                }
            }
        }

        private JsonObject TotalsRow(SourceRow row, RowKindRule kind, string basePath)
        {
            var totals = new JsonObject();
            foreach (var column in spec.ColumnMap)
            {
                var path = Strip(column.Target, "claim.");
                if (!MoneyRoots.Any(r => path.StartsWith(r, StringComparison.Ordinal)) && path != "recoverySubrogation")
                {
                    continue;
                }

                if (row.Cells.TryGetValue(Key(column.Source), out var cell) && ValueNormalizer.Normalize(column.Normalizer, cell.Text, glossary) is { } value)
                {
                    Set(totals, path, value);
                    SetLineage($"{basePath}.{path}", cell, "replay", cell.Text, cell.Confidence);
                }
            }

            if (kind.CountsRegex is not null && Regex.Match(row.Text, kind.CountsRegex) is { Success: true } m)
            {
                foreach (var name in new[] { "claimCount", "openCount", "closedCount" })
                {
                    if (m.Groups[name].Success)
                    {
                        totals[name] = ValueNormalizer.Number(decimal.Parse(m.Groups[name].Value, CultureInfo.InvariantCulture));
                        SetLineage($"{basePath}.{name}", row.Label, "replay", m.Value, row.Label?.Confidence ?? 1.0);
                    }
                }
            }

            return totals;
        }

        /// <summary>
        /// A total row whose label CU split across cells can carry every money cell one column off (08b Answers 1). When
        /// the row as read does not reconcile with the claims it totals, but read one column to the left or right every
        /// money value it prints does, the shifted reading replaces it. Replay-only, no model call; a row that ties
        /// neither way is left as read for the rules to fail.
        /// </summary>
        private void RealignTotals(SourceRow row, PeriodBuild? period, string basePath, JsonObject totals)
        {
            if (row.Keys is not { } keys)
            {
                return;
            }

            var claims = period?.Claims ?? _periods.SelectMany(p => p.Claims).ToList();
            var money = spec.ColumnMap
                .Select(c => (Column: c, Path: Strip(c.Target, "claim."), Index: Array.IndexOf(keys, Key(c.Source))))
                .Where(m => m.Index >= 0 && MoneyRoots.Any(r => m.Path.StartsWith(r, StringComparison.Ordinal)))
                .Select(m => (m.Column, m.Path, m.Index, Expected: Sum(claims, m.Path)))
                .Where(m => m.Expected is not null)
                .ToList();
            if (claims.Count == 0 || money.Count < 2)
            {
                return;
            }

            (int Tied, int Read, List<(string Path, JsonNode Value, SourceCell Cell)> Values) Reading(int offset)
            {
                var values = new List<(string, JsonNode, SourceCell)>();
                var tied = 0;
                foreach (var m in money)
                {
                    var cell = row.Columns.FirstOrDefault(c => c.Index == m.Index + offset).Cell;
                    if (cell is null || ValueNormalizer.Normalize(m.Column.Normalizer, cell.Text, glossary) is not { } value)
                    {
                        continue;
                    }

                    values.Add((m.Path, value, cell));
                    tied += Math.Abs(value.GetValue<decimal>() - m.Expected!.Value) <= 0.01m ? 1 : 0;
                }

                return (tied, values.Count, values);
            }

            var asRead = Reading(0);
            if (asRead.Tied == asRead.Read)
            {
                return;
            }

            foreach (var offset in new[] { -1, 1 })
            {
                var shifted = Reading(offset);
                if (shifted.Read >= 2 && shifted.Tied == shifted.Read && shifted.Read >= asRead.Read)
                {
                    foreach (var m in money)
                    {
                        RemovePath(totals, m.Path);
                        Lineage.Remove($"{basePath}.{m.Path}");
                    }

                    foreach (var (path, value, cell) in shifted.Values)
                    {
                        Set(totals, path, value);
                        SetLineage($"{basePath}.{path}", cell, "replay", cell.Text, cell.Confidence);
                    }

                    StructuralRepairs.Add($"{basePath}: money cells read one column {(offset < 0 ? "left" : "right")} (row label split across cells); {shifted.Tied} total(s) reconcile");
                    return;
                }
            }
        }

        private static decimal? Sum(IEnumerable<JsonObject> claims, string path)
        {
            var values = claims.Select(c => Get(c, path)).OfType<JsonNode>().Select(v => v.GetValue<decimal>()).ToList();
            return values.Count == 0 ? null : values.Sum();
        }

        private void Derive(JsonObject target, string basePath, string appliesTo)
        {
            foreach (var rule in spec.DerivedRules.Where(r => r.AppliesTo.Contains(appliesTo)))
            {
                if (rule.When == "absent" && Get(target, rule.Target) is not null)
                {
                    continue;
                }

                var operands = rule.Sum.Select(p => Get(target, p)).ToList();
                if (operands.Any(o => o is null))
                {
                    continue;
                }

                var sum = operands.Sum(o => o!.GetValue<decimal>());
                Set(target, rule.Target, ValueNormalizer.Number(sum));
                var confidence = rule.Sum.Select(p => Lineage.TryGetValue($"{basePath}.{p}", out var l) ? l.Confidence ?? 1.0 : 1.0).Min();
                SetLineage($"{basePath}.{rule.Target}", null, "derived", string.Join(" + ", rule.Sum.Select(p => $"{basePath}.{p}")), confidence);
            }
        }

        // ------------------------------------------------------------------ helpers

        private void SetLineage(string path, SourceCell? source, string extractor, string? sourceText, double confidence) =>
            Lineage[path] = new LineageRecord
            {
                DocumentId = graph.DocumentId,
                Page = source?.Sheet is null ? source?.Page : null,
                Polygon = source?.Polygon,
                Sheet = source?.Sheet,
                Cell = source?.A1,
                SourceText = sourceText,
                Extractor = extractor,
                FormatId = spec.FormatId,
                FormatVersion = spec.Version.ToString(CultureInfo.InvariantCulture),
                Confidence = Math.Round(confidence, 4),
            };

        private SourceCell FromCell(GraphCell cell) =>
            new(cell.RawValue.Trim(), cell.Page, cell.Polygon, cell.Sheet, cell.A1,
                cell.Sheet is not null ? 1.0 : Geometry.MinWordConfidence(_wordsByPage.GetValueOrDefault(cell.Page) ?? [], cell.Polygon));

        private SourceCell FromParagraph(GraphParagraph paragraph, string text) =>
            new(text, paragraph.Page, paragraph.Polygon, null, null, Geometry.MinWordConfidence(_wordsByPage.GetValueOrDefault(paragraph.Page) ?? [], paragraph.Polygon));

        private static string Value(GraphCell cell) => cell.ValueType == CellValueType.Date ? cell.TypedValue ?? cell.RawValue : cell.RawValue;

        /// <summary>
        /// Y of the top-left corner (CU/DI polygons start top-left, clockwise). On a skewed scan the bounding-box top of a
        /// full-width table can sit above the heading that precedes it; top-left corners, both near the left margin, do not
        /// (brief 08: a 2° scan attached a period's table to the previous period).
        /// </summary>
        private static double Top(List<double>? polygon) => polygon is { Count: >= 8 } ? polygon[1] : 0;

    }

    internal static string Key(string text) => CanonicalComparer.NormalizeText(text);

    private static string Strip(string path, string prefix) => path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;

    private static void Set(JsonObject root, string path, JsonNode value)
    {
        var parts = path.Split('.');
        var node = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (node[parts[i]] is not JsonObject child)
            {
                node[parts[i]] = child = [];
            }

            node = child;
        }

        node[parts[^1]] = value;
    }

    private static JsonNode? Get(JsonObject root, string path)
    {
        JsonNode? node = root;
        foreach (var part in path.Split('.'))
        {
            node = node is JsonObject o ? o[part] : null;
        }

        return node;
    }
}
