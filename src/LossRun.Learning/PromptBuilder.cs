using System.Globalization;
using System.Text;
using LossRun.Contracts;
using LossRun.Formats;
using LossRun.Rules;

namespace LossRun.Learning;

/// <summary>
/// Prompt layout for caching (carrier-format-memory.md, cost levers; azure-extraction-stack.md, prompt caching): a static
/// prefix that is byte-identical across every learn and delta call (instructions, replay semantics, rule catalog,
/// glossary, code-set names, the spec schema and a worked example — far above the 1,024-token cache minimum), then the
/// per-document part. Changing the prefix text means bumping <see cref="Version"/>.
/// </summary>
public static class PromptBuilder
{
    public const string Version = "learn-v5";

    private const int MaxMarkdownChars = 12_000;
    private const int MaxParagraphs = 80;

    /// <summary>The static prefix (built once per process; identical bytes for every call).</summary>
    public static string StaticPrefix { get; } = BuildPrefix(CanonicalData.Glossary, CanonicalData.CodeSets, RuleCatalog.Embedded);

    private static string BuildPrefix(Glossary glossary, CodeSets codeSets, RuleCatalog catalog)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"""
            # Role ({Version})
            You write and repair CarrierFormat specs for workers' compensation loss runs. A spec is a small declarative
            program that a deterministic replay engine executes on a document graph (Azure Content Understanding layout:
            paragraphs, tables, cells, OCR words; or spreadsheet cells) to produce a canonical loss-run document. The spec
            you write is replayed on the same document immediately and verified against the document's own printed
            totals and the rule catalog below; failures come back to you. Once verified it is replayed on every future
            document of this carrier format with no model call, so it must be general for the format (regexes that match
            the layout, not this document's values) and exact about the printed text.

            # How replay executes a spec (follow these semantics exactly)
            - Header matching: printed header text and columnMap.source are compared after normalization (lower case,
              punctuation removed, whitespace collapsed). Use the header text exactly as printed in the table header cells
              listed in the document part. Stacked headers are composed ("Indemnity Paid").
            - A table is used when at least tableLocator.headerMatchMin (default 0.8) of the distinct columnMap sources
              appear among its headers. Tables that do not qualify (e.g. a policy summary box) are ignored.
            - Every header of a used table must be mapped in columnMap or listed in ignoredHeaders; otherwise it is reported
              as unmapped. One source may map to several targets (e.g. Status → claim.status (enum) and claim.rawStatus (text)).
            - PDFs, periods.source = "blockAnchor": tableLocator.blockAnchor is a .NET regex matched against each paragraph's
              full text; each match opens a policy period and must capture the named groups policyNumber, effectiveDate and
              expirationDate. Tables below an anchor (same page, lower) or on later pages belong to that period. Anchor
              regexes should be anchored (^...$) and tolerant of extra spaces (\s+).
            - periods.source = "column": a column (periods.column, its printed header) holds the policy number on each row.
              Exports often repeat period and document values on every row: map such columns to period.effectiveDate,
              period.expirationDate (periods.source "column" only) or document.valuationDate | reportRunDate | carrierName |
              insuredName (spreadsheets) — the first row that has the value fills it. When another sheet summarizes the
              policies, periods.lookup reads it by policy number (keyHeader): the period dates from one range cell
              (rangeHeader + rangeRegex with effectiveDate/expirationDate groups) or from two date columns
              (effectiveHeader, expirationHeader), and summary values via subtotals.
            - Rows: each table row's text is its non-empty cells, trimmed, joined with single spaces in column order — the
              document part prints this text. tableLocator.rowKinds classifies a row by a regex over that text: subtotal
              (closes the current period's subtotals), grandTotal (report totals) or skip; first matching kind wins; any
              other row with at least one mapped value is a claim row. countsRegex (optional) reads named groups
              claimCount, openCount, closedCount from a subtotal or total row's text.
            - Money columns (targets claim.indemnity|medical|expense|total.paid|reserve|incurred, claim.recoverySubrogation)
              are also read from subtotal and grand-total rows into the period subtotals and report totals.
            - derivedRules compute a value that is not printed: target = sum of operands (paths relative to a claim or a
              totals block, e.g. indemnity.incurred = indemnity.paid + indemnity.reserve), when "absent" (only if not
              printed), appliesTo claim and/or totals. Add them when a component's incurred (or reserve) is not printed but
              its parts are, so totals reconcile.
            - Normalizers: text; date (MM/DD/YYYY and other common forms); currency ("1,234.00", "(12.00)", "$5"); integer;
              enum (requires glossaryField whose valueAliases map printed values, e.g. claim.status: O/C/R, Open/Closed);
              claimNumber (optional pattern with named groups + format to rebuild split OCR tokens); code (codeSystem);
              boolean (Y/N, Yes/No, True/False, X).
            - nullWhen lists printed values meaning "absent" (e.g. "", "N/A", "--").
            - documentFields locators: regex (named group "value", matched against each paragraph text — or each cell for
              spreadsheets — in reading order, first match wins), regexPresent (boolean: does any text match),
              paragraphRole (title, pageHeader, sectionHeading, ...), cell (sheet + a1), labelRight (sheet + label: the cell
              right of a label cell), const (value + reason: only for facts the document does not print, e.g.
              expenseTreatment). Always locate carrierName, insuredName, valuationDate (the "as of"/evaluation date),
              reportRunDate when printed, lineOfBusiness when printed, and declare expenseTreatment (separate when expense
              has its own columns; mergedIntoMedical; excluded; unknown).
            - periodBoundaries.expirationInclusive: true only when the run prints the last covered day (e.g. 06/30) instead
              of the anniversary date (07/01).
            - tableLocator.lineFallback (PDFs): when Content Understanding returned no table for a period block (typical for
              skewed scans), rows are rebuilt from OCR words: words are clustered into lines (lineTolerance x median word
              height), the header line is the line containing at least minHeaderMatch of the columnMap sources, and each
              word goes to the rightmost column whose header starts at or left of the word's centre. Enable it (enabled,
              deskew true) for every PDF format; it is only used when a block has no table.
            - validation.expectedApplicable lists the rule ids this format makes applicable; softOverrides are rare.
            - Do not invent columns: map only headers that are printed. Do not hard-code this document's values (claim
              numbers, amounts, policy numbers, names) in regexes; constants only in const locators with a reason.

            # Verification your spec must pass (on the same document)
            0 hard rule failures; no unmapped headers; every claim row has a claim number; every period has a policy number,
            effective and expiration dates; carrierName and valuationDate located; no normalization issues; and at least
            one printed subtotal or grand total reconciles to the claim rows (R-10 or R-12 pass). A rule that is "n/a" had
            missing operands; "not-informative" passed only because a value was derived from the others.
            Lint (also verified): columnMap targets are claim.* canonical paths only (period values come from blockAnchor or
            periods, subtotal and total rows from rowKinds); derivedRules paths are component.measure without a "claim."
            prefix; constants only for {string.Join(", ", SpecLint.ConstAllowed)} and only when the value (or a glossary alias of
            it) is NOT printed on page 1 — a printed value needs a regex locator; never assume a state, insured or date;
            expenseTreatment is "separate" whenever an expense column is mapped (even expense paid alone); a regex capture
            for a name must stop before the next printed label (paragraphs may merge several printed lines).

            # Rule catalog ({catalog.CatalogVersion})
            """);
        foreach (var rule in catalog.Rules)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {rule.Id} [{rule.Severity.ToString().ToLowerInvariant()}, {rule.Scope.ToString().ToLowerInvariant()}] {rule.Name}");
        }

        sb.AppendLine();
        sb.AppendLine($"# Canonical targets and header glossary ({glossary.GlossaryVersion}; target: printed aliases | value aliases)");
        foreach (var (field, entry) in glossary.Fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var aliases = string.Join(", ", entry.Aliases.OrderByDescending(a => a.Confidence).Take(8).Select(a => a.Header));
            var values = entry.ValueAliases is null ? "" : " | " + string.Join("; ", entry.ValueAliases.Select(v => $"{v.Key}: {string.Join(", ", v.Value.Select(a => a.Value))}"));
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {field}: {aliases}{values}");
        }

        sb.AppendLine("- claim.rawStatus: the printed status text (normalizer text), next to claim.status (enum)");
        sb.AppendLine("Composite header words (component + measure → claim.{component}.{measure}; a measure alone → claim.total.{measure}):");
        foreach (var (name, words) in glossary.CompositeHeaders.Components.Concat(glossary.CompositeHeaders.Measures))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {name}: {string.Join(", ", words.Select(w => w.Word))}");
        }

        sb.AppendLine();
        sb.AppendLine($"# Code systems ({codeSets.CodeSetsVersion}; normalizer code + codeSystem)");
        foreach (var (system, table) in codeSets.Tables.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {system}: {table.Name} (width {table.CodeWidth})");
        }

        sb.AppendLine();
        sb.AppendLine("# CarrierFormat JSON Schema (source of truth; you write everything except the pipeline-owned fields "
            + string.Join(", ", ModelSchema.PipelineOwned) + ")");
        sb.AppendLine(ModelSchema.SpecSchemaText.Trim());
        sb.AppendLine();
        sb.AppendLine("# Worked example: a hand-written, verified spec for a different carrier (landscape PDF, one table per policy period)");
        sb.AppendLine(ModelSchema.ExampleSpecText.Trim());
        return sb.ToString();
    }

    // ------------------------------------------------------------------ per-document part

    /// <summary>The per-document part of a learn request (after the cached prefix).</summary>
    public static string LearnDocument(DocumentGraph graph, SubmissionContext? submission, CarrierFormat? prior, string reason)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Task");
        sb.AppendLine(prior is null
            ? "Write a CarrierFormat spec for this document's format (a carrier/layout not in format memory)."
            : $"This carrier's last known spec ({prior.Ref}) no longer fits: {reason}. Propose the minimal change to it for the new layout; keep everything that still applies.");
        AppendDocument(sb, graph, submission);
        if (prior is not null)
        {
            sb.AppendLine("## Prior spec");
            sb.AppendLine(FormatJson.Write(prior));
        }

        return sb.ToString();
    }

    /// <summary>The per-document part of a delta request: only the unmapped headers, sample values, and the existing column map.</summary>
    public static string DeltaDocument(DocumentGraph graph, CarrierFormat spec, IReadOnlyList<string> unmapped)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Task (delta)");
        sb.AppendLine($"Format {spec.Ref} ({spec.CarrierName}) replays this document except for the unmapped headers below. Return column-map");
        sb.AppendLine("additions for these headers only (source = the header exactly as printed) and list in ignoredHeaders any of them that");
        sb.AppendLine("carry nothing the canonical schema stores. Do not change existing entries.");
        sb.AppendLine();
        sb.AppendLine("## Unmapped headers with sample values (up to 3 claim rows each)");
        foreach (var header in unmapped)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- \"{header}\": {string.Join(" | ", SampleValues(graph, header).Select(v => $"\"{v}\""))}");
        }

        sb.AppendLine();
        sb.AppendLine("## Existing column map");
        foreach (var column in spec.ColumnMap)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- \"{column.Source}\" → {column.Target} ({column.Normalizer.Type}{(column.Normalizer.GlossaryField is { } g ? $", {g}" : "")})");
        }

        return sb.ToString();
    }

    /// <summary>First non-empty values under a printed header (claim rows of the tables that print it).</summary>
    public static IReadOnlyList<string> SampleValues(DocumentGraph graph, string header, int max = 3)
    {
        var key = CanonicalComparer.NormalizeText(header);
        var values = new List<string>();
        foreach (var table in graph.Tables)
        {
            var index = table.HeaderTexts.FindIndex(h => CanonicalComparer.NormalizeText(h) == key);
            if (index < 0)
            {
                continue;
            }

            var cells = graph.Cells.Where(c => c.TableId == table.Id && (table.SheetName is null || c.Sheet == table.SheetName)).ToList();
            var top = cells.Count == 0 ? 0 : cells.Min(c => c.Row);
            var left = table.SheetName is null ? 0 : cells.Count == 0 ? 0 : cells.Min(c => c.Column);
            var headerRows = table.HeaderRows.Select(r => r + (table.SheetName is null ? 0 : top)).ToHashSet();
            values.AddRange(cells.Where(c => !headerRows.Contains(c.Row) && c.Column - left == index && c.RawValue.Trim().Length > 0)
                .OrderBy(c => c.Row).Select(c => c.RawValue.Trim()));
        }

        return values.Distinct(StringComparer.Ordinal).Take(max).ToList();
    }

    private static void AppendDocument(StringBuilder sb, DocumentGraph graph, SubmissionContext? submission)
    {
        var scanned = graph.Words.Count > 0 && graph.Words.Average(w => w.Confidence) < 0.995;
        sb.AppendLine();
        sb.AppendLine("## Document");
        sb.AppendLine(CultureInfo.InvariantCulture, $"fileKind: {(graph.SourceFile.Kind is FileKind.Xlsx or FileKind.Xls or FileKind.Csv ? "spreadsheet" : "pdf")} ({graph.SourceFile.Kind}); pages/sheets: {graph.Pages.Count}; text source: {(graph.SourceFile.Kind is not (FileKind.Xlsx or FileKind.Xls or FileKind.Xlsb or FileKind.Csv) ? scanned ? "OCR (scanned)" : "text layer" : "cells")}");
        if (submission is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"submission: carrierHint={submission.CarrierHint ?? "none"}; uploaderRole={submission.UploaderRole}");
        }

        var pages = graph.Pages.OrderBy(p => p.Number).Take(3).ToList();
        var markdown = string.Join("\n\n", pages.Where(p => p.Markdown is not null).Select(p => $"<!-- page {p.Number}{(p.SheetName is null ? "" : $" sheet {p.SheetName}")} -->\n{p.Markdown}"));
        if (markdown.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Layout markdown (first pages)");
            sb.AppendLine(markdown.Length > MaxMarkdownChars ? markdown[..MaxMarkdownChars] + "\n…(truncated)" : markdown);
        }

        var firstPages = pages.Select(p => p.Number).ToHashSet();
        var paragraphs = graph.Paragraphs.Where(p => firstPages.Contains(p.Page)).OrderBy(p => p.Page).ThenBy(p => p.SpanOffset ?? 0).Take(MaxParagraphs).ToList();
        if (paragraphs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Paragraphs (page, role: exact text) — candidates for documentFields and blockAnchor");
            foreach (var p in paragraphs)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- p{p.Page} {p.Role ?? "-"}: {p.Text}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Tables (header cells with column index and left x; rows as replay sees them)");
        if (graph.Tables.Count == 0)
        {
            sb.AppendLine("No tables were detected. The claim rows must come from tableLocator.lineFallback (OCR lines); use the header words as printed.");
        }

        foreach (var table in graph.Tables)
        {
            var cells = graph.Cells.Where(c => c.TableId == table.Id && (table.SheetName is null || c.Sheet == table.SheetName)).ToList();
            sb.AppendLine(CultureInfo.InvariantCulture, $"### {table.Id} page {table.Page}{(table.SheetName is null ? "" : $" sheet \"{table.SheetName}\" {table.Range}")}: {table.RowCount} rows x {table.ColumnCount} columns, header rows [{string.Join(",", table.HeaderRows)}]");
            var top = cells.Count == 0 ? 0 : cells.Min(c => c.Row);
            var left = table.SheetName is null ? 0 : cells.Count == 0 ? 0 : cells.Min(c => c.Column);
            var headerRows = table.HeaderRows.Select(r => r + (table.SheetName is null ? 0 : top)).ToHashSet();
            for (var i = 0; i < table.HeaderTexts.Count; i++)
            {
                var headerCell = cells.Where(c => headerRows.Contains(c.Row) && c.Column - left == i).MaxBy(c => c.Row);
                var x = headerCell?.Polygon is { Count: >= 2 } poly ? $" x={poly.Where((_, k) => k % 2 == 0).Min():0.00}" : "";
                var resolved = table.HeaderFields.ElementAtOrDefault(i) is { } f ? $" (glossary: {f})" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [{i}] \"{table.HeaderTexts[i]}\"{x}{(headerCell?.A1 is { } a1 ? $" {a1}" : "")}{resolved}");
            }

            var rows = cells.Where(c => !headerRows.Contains(c.Row)).GroupBy(c => c.Row).OrderBy(g => g.Key)
                .Select(g => string.Join(" ", g.OrderBy(c => c.Column).Where(c => c.RawValue.Trim().Length > 0).Select(c => c.RawValue.Trim())))
                .Where(t => t.Length > 0).ToList();
            var shown = rows.Count <= 8 ? rows : [.. rows.Take(5), "…", .. rows.TakeLast(3)];
            foreach (var row in shown)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  row: {row}");
            }
        }

        if (graph.SourceFile.Kind is FileKind.Xlsx or FileKind.Xls)
        {
            sb.AppendLine();
            sb.AppendLine("## Cells outside tables (sheet!A1: value) — candidates for documentFields");
            foreach (var cell in graph.Cells.Where(c => c.TableId is null).OrderBy(c => c.Sheet, StringComparer.Ordinal).ThenBy(c => c.Row).ThenBy(c => c.Column).Take(60))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {cell.Sheet}!{cell.A1}: {cell.TypedValue ?? cell.RawValue}");
            }
        }
    }
}
