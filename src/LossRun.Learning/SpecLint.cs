using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LossRun.Contracts;
using LossRun.Formats;
using LossRun.Formats.Replay;

namespace LossRun.Learning;

/// <summary>
/// Deterministic checks on a candidate spec that the totals and rule checks cannot see (found on the first live learn
/// run, brief 06 report): targets the replay never reads, malformed derived-rule paths, constants that assert facts
/// the document does not print, an expense treatment that contradicts the column map, and document-field captures that
/// run into the next printed label. Each finding is a verification issue fed back to the model; none is auto-fixed.
/// </summary>
public static partial class SpecLint
{
    /// <summary>Document fields a spreadsheet's column map may fill from a column repeated on every row.</summary>
    public static readonly string[] RowLevelDocumentFields = ["document.valuationDate", "document.reportRunDate", "document.carrierName", "document.insuredName"];

    /// <summary>Document fields a format may declare as a constant (facts about the layout, not about the account).</summary>
    public static readonly string[] ConstAllowed = ["document.expenseTreatment", "document.carrierName", "document.lineOfBusiness", "document.noLossesStatement"];

    private static readonly Lazy<(HashSet<string> Claim, HashSet<string> Document)> Paths = new(BuildPaths);

    /// <summary>The canonical target a misplaced row-level column most likely meant (pilot run: claim.valuationDate, claim.policyNumber).</summary>
    private static string? Suggest(CarrierFormat spec, ColumnMapping column)
    {
        var leaf = column.Target[(column.Target.LastIndexOf('.') + 1)..];
        if (leaf is "policyNumber" or "effectiveDate" or "expirationDate")
        {
            return $"a policy value repeated on every row is period.{leaf}, with periods.source = \"column\" and periods.column = the policy number header";
        }

        if (leaf is "rawCarrier" or "carrier")
        {
            leaf = "carrierName";
        }

        var document = $"document.{leaf}";
        return RowLevelDocumentFields.Contains(document) && spec.FileKind == "spreadsheet"
            ? $"a document value repeated on every row maps to {document}"
            : null;
    }

    /// <summary>
    /// Brief 08b (learn-reliability study: the CSV carrier's failed learns mapped repeated columns to claim.valuationDate /
    /// claim.carrierName / claim.policyNumber in 6 of 16 failed trials despite the lint hint): on a spreadsheet, a column map
    /// entry whose target is not canonical but whose leaf is a row-level document or period value is retargeted to that
    /// value, without a model call. A policy-number column also makes periods come from that column. Returns what changed.
    /// </summary>
    /// <summary>
    /// Brief 08c (08b Answers 2, generalized to learned specs): CU drops separator punctuation when a total-row label spans
    /// cells ("Account Total - 57 Claims" read as "Account Total" | "57 Claims"; "GRAND TOTAL (50 claims" without its "(").
    /// On a PDF spec, a row-kind regex that requires a literal "-", "(" or ")" then misses the row, which is read as a claim
    /// row instead. Those separators are made optional in row-kind and counts regexes, without a model call, as long as the
    /// regex still compiles. Returns what changed.
    /// </summary>
    internal static IReadOnlyList<string> RelaxRowKindPunctuation(CarrierFormat spec)
    {
        var notes = new List<string>();
        if (spec.FileKind != "pdf")
        {
            return notes;
        }

        foreach (var kind in spec.TableLocator.RowKinds.Where(k => k.Kind is "subtotal" or "grandTotal"))
        {
            foreach (var (name, get, set) in new (string, Func<string?>, Action<string>)[]
                     {
                         ("regex", () => kind.Regex, v => kind.Regex = v),
                         ("countsRegex", () => kind.CountsRegex, v => kind.CountsRegex = v),
                     })
            {
                if (get() is not { } pattern)
                {
                    continue;
                }

                var relaxed = RelaxedSeparators().Replace(pattern, m => m.Value switch
                {
                    @"\(" => @"\(?",
                    @"\)" => @"\)?",
                    _ => @"\s*-?\s*",
                });
                if (relaxed == pattern || !Compiles(relaxed))
                {
                    continue;
                }

                set(relaxed);
                notes.Add($"rowKinds {kind.Kind}.{name}: separators optional ({pattern} → {relaxed})");
            }
        }

        return notes;
    }

    private static bool Compiles(string pattern)
    {
        try
        {
            _ = new Regex(pattern);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A literal "(" or ")" not already optional, or a required dash between optional/required spaces.</summary>
    [GeneratedRegex(@"\\\((?![?*])|\\\)(?![?*])|\\s[*+]-\\s[*+]|\\s[*+]-(?![?*])|-\\s[*+]")]
    private static partial Regex RelaxedSeparators();

    private static bool IsRowLevelTarget(CarrierFormat spec, ColumnMapping c) =>
        RowLevelDocumentFields.Contains(c.Target) || c.Target is "period.policyNumber" or "period.effectiveDate" or "period.expirationDate";

    /// <summary>
    /// Brief 13 (corpus v3): a WCIO code column mapped to the whole coded field (<c>claim.natureOfInjury</c> with an
    /// <c>integer</c> normalizer) failed the type check on every row and all five learn iterations, because the canonical
    /// field is a {code, text, codeSystem} object. Such a mapping is retargeted to <c>.code</c> with a <c>code</c> normalizer
    /// and the WCIO code system (or to <c>.text</c> when it was read as text), without a model call. Returns what changed.
    /// </summary>
    internal static IReadOnlyList<string> RetargetCodedColumns(CarrierFormat spec)
    {
        var notes = new List<string>();
        foreach (var column in spec.ColumnMap)
        {
            if (!CodeSystems.TryGetValue(column.Target, out var system))
            {
                continue;
            }

            var asText = column.Normalizer.Type is "text" or "enum";
            var target = $"{column.Target}.{(asText ? "text" : "code")}";
            if (spec.ColumnMap.Any(c => c != column && c.Target == target))
            {
                continue;
            }

            notes.Add($"columnMap \"{column.Source}\": {column.Target} ({column.Normalizer.Type}) → {target}{(asText ? "" : " (code)")}");
            column.Target = target;
            if (!asText)
            {
                column.Normalizer = new NormalizerSpec { Type = "code", CodeSystem = system, GlossaryField = column.Normalizer.GlossaryField };
            }
        }

        return notes;
    }

    /// <summary>
    /// Brief 13 (corpus v3, then the live system): a learned workbook spec read its summary sheet for period dates only
    /// (<c>periods.lookup.subtotals</c> empty), so it was admitted by the weaker spreadsheet-rules gate and a workbook whose
    /// printed policy total was $100 off its claim rows was delivered. When the lookup sheet prints count or total-incurred
    /// columns the glossary names unambiguously, they are mapped as subtotals without a model call; verification then ties
    /// them (R-10/R-11) and the spreadsheet-totals gate applies. Returns what changed.
    /// </summary>
    internal static IReadOnlyList<string> MapLookupSubtotals(CarrierFormat spec, DocumentGraph graph, Glossary glossary)
    {
        var notes = new List<string>();
        if (spec.FileKind != "spreadsheet" || spec.Periods.Lookup is not { Subtotals.Count: 0 } lookup
            || graph.Tables.FirstOrDefault(t => t.SheetName == lookup.Sheet) is not { } table)
        {
            return notes;
        }

        string[] used = [lookup.KeyHeader, lookup.RangeHeader ?? "", lookup.EffectiveHeader ?? "", lookup.ExpirationHeader ?? ""];
        foreach (var header in table.HeaderTexts.Where(h => !used.Any(u => CanonicalComparer.NormalizeText(u) == CanonicalComparer.NormalizeText(h))))
        {
            var path = SummaryFields.Where(f => glossary.Fields.TryGetValue(f.Field, out var entry)
                    && entry.Aliases.Any(a => a.Header != "TOTAL" && CanonicalComparer.NormalizeText(a.Header) == CanonicalComparer.NormalizeText(header)))
                .Select(f => f.Path).FirstOrDefault();
            if (path is not null && !lookup.Subtotals.ContainsValue(path))
            {
                lookup.Subtotals[header] = path;
                notes.Add($"periods.lookup.subtotals \"{header}\" → {path} (summary sheet {lookup.Sheet})");
            }
        }

        return notes;
    }

    /// <summary>Summary-sheet columns that map to one subtotal without ambiguity (money other than total incurred is left to the model).</summary>
    private static readonly (string Field, string Path)[] SummaryFields =
    [
        ("period.subtotals.claimCount", "claimCount"), ("document.reportTotals.claimCount", "claimCount"),
        ("period.subtotals.openCount", "openCount"), ("document.reportTotals.openCount", "openCount"),
        ("period.subtotals.closedCount", "closedCount"), ("document.reportTotals.closedCount", "closedCount"),
        ("claim.total.incurred", "total.incurred"),
    ];

    private static readonly Dictionary<string, string> CodeSystems = new(StringComparer.Ordinal)
    {
        ["claim.natureOfInjury"] = "WCIO-Nature", ["claim.causeOfInjury"] = "WCIO-Cause", ["claim.partOfBody"] = "WCIO-PartOfBody",
    };

    internal static IReadOnlyList<string> RetargetRowLevelColumns(CarrierFormat spec)
    {
        var notes = new List<string>();
        if (spec.FileKind != "spreadsheet")
        {
            return notes;
        }

        var (claimPaths, _) = Paths.Value;
        foreach (var column in spec.ColumnMap.Where(c => !claimPaths.Contains(c.Target) && !IsRowLevelTarget(spec, c) && (c.Target.StartsWith("claim.", StringComparison.Ordinal)
                     || c.Target.StartsWith("document.", StringComparison.Ordinal))).ToList())
        {
            var leaf = column.Target[(column.Target.LastIndexOf('.') + 1)..];
            leaf = leaf is "rawCarrier" or "carrier" ? "carrierName" : leaf;
            // "claim.periodEffectiveDate" / "policyEffectiveDate" → the period value.
            foreach (var prefix in new[] { "period", "policy" })
            {
                if (leaf.Length > prefix.Length && leaf.StartsWith(prefix, StringComparison.Ordinal) && char.IsUpper(leaf[prefix.Length]) && leaf != "policyNumber")
                {
                    leaf = char.ToLowerInvariant(leaf[prefix.Length]) + leaf[(prefix.Length + 1)..];
                }
            }

            string? target = null;
            if (column.Target.StartsWith("document.", StringComparison.Ordinal) && claimPaths.Contains($"claim.{leaf}"))
            {
                target = $"claim.{leaf}"; // a value printed per row (e.g. line of business) belongs to the claim
            }
            else if (leaf == "policyNumber")
            {
                target = "period.policyNumber";
                if (spec.Periods.Source != "column")
                {
                    (spec.Periods.Source, spec.Periods.Column) = ("column", column.Source);
                }
                else
                {
                    spec.Periods.Column ??= column.Source;
                }
            }
            else if (leaf is "effectiveDate" or "expirationDate")
            {
                target = $"period.{leaf}";
            }
            else if (RowLevelDocumentFields.Contains($"document.{leaf}"))
            {
                target = $"document.{leaf}";
            }

            if (target is not null && !spec.ColumnMap.Any(c => c != column && c.Target == target))
            {
                notes.Add($"columnMap \"{column.Source}\": {column.Target} → {target}");
                column.Target = target;
            }
        }

        // A document value read from a column on every row needs no second, cell-level locator (c5: a labelRight locator
        // for "Valuation Date" read the header row's neighbour, "Claim Number", while the column map read the right value).
        foreach (var field in spec.DocumentFields.Where(f => RowLevelDocumentFields.Contains(f.Target) && spec.ColumnMap.Any(c => c.Target == f.Target)).ToList())
        {
            spec.DocumentFields.Remove(field);
            notes.Add($"documentFields {field.Target}: dropped ({field.Locator.Type} locator); the column map reads it on every row");
        }

        return notes;
    }

    public static IReadOnlyList<string> Check(CarrierFormat spec, ReplayResult replay, DocumentGraph? graph = null, Glossary? glossary = null)
    {
        var issues = new List<string>();
        var (claimPaths, documentPaths) = Paths.Value;

        // The policy column of a periods.source = "column" format may be declared as period.policyNumber (the hand xlsx spec does).
        bool PeriodColumn(ColumnMapping c) =>
            c.Target == "period.policyNumber" && spec.Periods is { Source: "column", Column: { } col } && CanonicalComparer.NormalizeText(col) == CanonicalComparer.NormalizeText(c.Source)
            // Exports that repeat period dates / document values on every row (RowLevelValues in the replay engine).
            || c.Target is "period.effectiveDate" or "period.expirationDate" && spec.Periods.Source == "column"
            || RowLevelDocumentFields.Contains(c.Target) && spec.FileKind == "spreadsheet";
        foreach (var column in spec.ColumnMap.Where(c => !claimPaths.Contains(c.Target) && !PeriodColumn(c)))
        {
            issues.Add(Suggest(spec, column) is { } hint
                ? $"lint: columnMap \"{column.Source}\" → {column.Target} is not a canonical path; {hint}"
                : $"lint: columnMap \"{column.Source}\" → {column.Target}: replay reads only claim.* canonical paths ({(column.Target.StartsWith("period.", StringComparison.Ordinal) ? "period values come from blockAnchor/periods, subtotal rows from rowKinds" : "unknown path")}); remove it or map the header to a claim field, or list the header in ignoredHeaders");
        }

        // Summary-sheet subtotals land in the period's subtotals, so their targets are subtotal-relative (eval run, c4:
        // "document.reportTotals.claimCount" / "claim.total.incurred" published and every subtotal scored wrong).
        foreach (var (header, target) in spec.Periods.Lookup?.Subtotals ?? [])
        {
            if (!SubtotalPath().IsMatch(target))
            {
                var leaf = target.Replace("document.reportTotals.", "", StringComparison.Ordinal).Replace("period.subtotals.", "", StringComparison.Ordinal)
                    .Replace("claim.", "", StringComparison.Ordinal);
                issues.Add($"lint: periods.lookup.subtotals \"{header}\" → {target}: targets are relative to the period's subtotals (claimCount, openCount, closedCount, total.incurred, medical.paid, …){(SubtotalPath().IsMatch(leaf) ? $"; use {leaf}" : "")}");
            }
        }

        foreach (var rule in spec.DerivedRules)
        {
            foreach (var path in rule.Sum.Prepend(rule.Target).Where(p => !MoneyPath().IsMatch(p)))
            {
                issues.Add($"lint: derivedRules path \"{path}\" must be relative to a claim or totals block, e.g. indemnity.incurred (component.measure, no 'claim.' prefix)");
            }
        }

        foreach (var field in spec.DocumentFields)
        {
            if (!documentPaths.Contains(field.Target))
            {
                issues.Add($"lint: documentFields target {field.Target} is not a canonical document field");
            }

            if (field.Locator.Type == "const" && !ConstAllowed.Contains(field.Target))
            {
                issues.Add($"lint: {field.Target} is declared as a constant, but constants may only state layout facts ({string.Join(", ", ConstAllowed)}); locate it in the document or omit it — never assume it");
            }
        }

        if (graph is not null)
        {
            issues.AddRange(PrintedConstants(spec, graph, glossary ?? CanonicalData.Glossary));
        }

        var expenseColumns = spec.ColumnMap.Any(c => c.Target.StartsWith("claim.expense.", StringComparison.Ordinal));
        var treatment = spec.DocumentFields.FirstOrDefault(f => f.Target == "document.expenseTreatment" && f.Locator.Type == "const")?.Locator.Value?.ToString();
        if (expenseColumns && treatment is not null && treatment != "separate")
        {
            issues.Add($"lint: expenseTreatment is \"{treatment}\" but the column map reads expense columns ({string.Join(", ", spec.ColumnMap.Where(c => c.Target.StartsWith("claim.expense.", StringComparison.Ordinal)).Select(c => c.Source))}); expense printed in its own columns is \"separate\" even when only expense paid is printed");
        }

        // A text capture that contains a date or another "Label:" ran past the end of its value (merged paragraphs).
        foreach (var path in new[] { "carrierName", "insuredName", "tpaName" })
        {
            var value = path switch { "carrierName" => replay.Document.CarrierName, "insuredName" => replay.Document.InsuredName, _ => replay.Document.TpaName };
            var locator = spec.DocumentFields.FirstOrDefault(f => f.Target == $"document.{path}")?.Locator;
            if (value is not null && locator?.Type == "regex" && (DateLike().IsMatch(value) || LabelLike().IsMatch(value)))
            {
                issues.Add($"lint: document.{path} captured \"{value}\", which runs into another printed label or date; end the capture before the next label (e.g. a lookahead)");
            }
        }

        return issues;
    }

    /// <summary>
    /// 06 Answers 3: a constant is allowed only when its value is not printed. If the value — or a glossary value alias
    /// of it (e.g. "Workers Compensation" for lineOfBusiness WC) — appears on page 1, the spec must locate it with a regex.
    /// Phrases shorter than 4 characters are not searched ("WC" also occurs inside policy numbers).
    /// </summary>
    internal static IEnumerable<string> PrintedConstants(CarrierFormat spec, DocumentGraph graph, Glossary glossary) =>
        PrintedConstantMatches(spec, graph, glossary).Select(m =>
            $"lint: {m.Field.Target} is declared as the constant \"{m.Value}\" but \"{m.Printed}\" is printed on page 1; locate it with a regex locator (constants only for values the document does not print)");

    /// <summary>
    /// Brief 08b (learn-reliability study: 15 of 20 failed learns ended on this lint, often with an otherwise verified spec):
    /// a constant whose value is printed on page 1 is rewritten — without a model call — as a regex locator that captures
    /// the printed phrase, so the value comes from the document as 06 Answers 3 requires (a later document that does not
    /// print it reads the field as missing instead of assuming it). Returns what was rewritten.
    /// </summary>
    internal static IReadOnlyList<string> LocatePrintedConstants(CarrierFormat spec, DocumentGraph graph, Glossary glossary)
    {
        var notes = new List<string>();
        foreach (var (field, value, printed) in PrintedConstantMatches(spec, graph, glossary).ToList())
        {
            // A date differs per document (brief 13: a learned valuation date "2024-11-10" became a regex for that literal,
            // which on the next workbook matched a claim's date). Locate it by the label printed left of it, or not at all.
            if (CanonicalComparer.NormalizeDate(value) is { } date)
            {
                var cell = graph.Cells.FirstOrDefault(c => CanonicalComparer.NormalizeDate(c.RawValue) == date && c.Column > 0);
                var label = cell is null ? null : graph.Cells.FirstOrDefault(c => c.Page == cell.Page && c.Row == cell.Row && c.Column == cell.Column - 1
                    && CanonicalComparer.NormalizeDate(c.RawValue) is null && !string.IsNullOrWhiteSpace(c.RawValue))?.RawValue;
                if (label is null)
                {
                    continue; // left to the model (the lint still names it)
                }

                field.Locator = new FieldLocator { Type = "labelRight", Label = label.Trim() };
                field.Normalizer = new NormalizerSpec { Type = "date", GlossaryField = field.Target };
                field.Reason = $"autofix: the date constant \"{value}\" is printed right of \"{label.Trim()}\"; located by that label";
                notes.Add($"{field.Target}: date constant \"{value}\" → labelRight \"{label.Trim()}\"");
                continue;
            }

            var pattern = "(?i)(?<value>" + string.Join("[^A-Za-z0-9]+", printed.Split(' ').Select(System.Text.RegularExpressions.Regex.Escape)) + ")";
            field.Locator = new FieldLocator { Type = "regex", Pattern = pattern };
            field.Normalizer = glossary.Fields.TryGetValue(field.Target, out var entry) && entry.ValueAliases is { Count: > 0 }
                ? new NormalizerSpec { Type = "enum", GlossaryField = field.Target }
                : new NormalizerSpec { Type = "text" };
            field.Reason = $"autofix: the constant \"{value}\" is printed on page 1 as \"{printed}\"; located instead of assumed";
            notes.Add($"{field.Target}: constant \"{value}\" → located \"{printed}\"");
        }

        return notes;
    }

    private static IEnumerable<(DocumentFieldSpec Field, string Value, string Printed)> PrintedConstantMatches(CarrierFormat spec, DocumentGraph graph, Glossary glossary)
    {
        var first = graph.Pages.OrderBy(p => p.Number).FirstOrDefault()?.Number;
        var page = " " + string.Join(" ", graph.Paragraphs.Where(p => p.Page == first).Select(p => p.Text)
            .Concat(graph.Cells.Where(c => c.Page == first).Select(c => c.RawValue))
            .Select(CanonicalComparer.NormalizeText)) + " ";
        foreach (var field in spec.DocumentFields.Where(f => f.Locator.Type == "const" && f.Locator.Value is { ValueKind: System.Text.Json.JsonValueKind.String }))
        {
            var value = field.Locator.Value!.Value.GetString()!;
            var phrases = new List<string> { value };
            if (glossary.Fields.TryGetValue(field.Target, out var entry) && entry.ValueAliases?.FirstOrDefault(v => CanonicalComparer.NormalizeText(v.Key) == CanonicalComparer.NormalizeText(value)) is { Value: { } aliases })
            {
                phrases.AddRange(aliases.Select(a => a.Value));
            }

            var printed = phrases.Select(CanonicalComparer.NormalizeText).Where(p => p.Length >= 4).FirstOrDefault(p => page.Contains($" {p} ", StringComparison.Ordinal));
            if (printed is not null)
            {
                yield return (field, value, printed);
            }
        }
    }

    private static (HashSet<string>, HashSet<string>) BuildPaths()
    {
        var schema = JsonNode.Parse(CanonicalData.CanonicalSchemaJson)!;
        var defs = schema["$defs"]!.AsObject();
        static string? Ref(JsonNode? node) =>
            node?["$ref"]?.GetValue<string>() ?? (node?["anyOf"] as JsonArray)?.Select(a => a?["$ref"]?.GetValue<string>()).FirstOrDefault(r => r is not null);

        IEnumerable<string> Expand(string prefix, JsonObject properties) => properties.SelectMany(p =>
        {
            var reference = Ref(p.Value)?.Split('/').Last();
            return reference is not null && defs[reference]?["properties"] is JsonObject nested && reference is "MoneyTriplet" or "CodedValue"
                ? nested.Select(n => $"{prefix}{p.Key}.{n.Key}")
                : [$"{prefix}{p.Key}"];
        });

        var claim = Expand("claim.", defs["Claim"]!["properties"]!.AsObject()).ToHashSet(StringComparer.Ordinal);
        string[] structural = ["schemaVersion", "documentId", "policyPeriods", "lineage", "reportTotals"];
        var document = Expand("document.", schema["properties"]!.AsObject()).Where(p => !structural.Contains(p["document.".Length..].Split('.')[0]))
            .ToHashSet(StringComparer.Ordinal);
        return (claim, document);
    }

    [GeneratedRegex(@"^(indemnity|medical|expense|total)\.(paid|reserve|incurred)$")]
    private static partial Regex MoneyPath();

    [GeneratedRegex(@"\d{1,2}/\d{1,2}/\d{2,4}|\d{4}-\d{2}-\d{2}")]
    private static partial Regex DateLike();

    [GeneratedRegex(@"\b[A-Z][A-Za-z ]{2,30}:\s")]
    private static partial Regex LabelLike();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(claimCount|openCount|closedCount|recoverySubrogation|(indemnity|medical|expense|total)\.(paid|reserve|incurred))$")]
    private static partial System.Text.RegularExpressions.Regex SubtotalPath();
}
