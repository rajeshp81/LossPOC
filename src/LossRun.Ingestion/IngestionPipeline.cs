using System.Security.Cryptography;
using LossRun.Contracts;
using LossRun.Ingestion.ContentUnderstanding;
using LossRun.Ingestion.Metering;
using LossRun.Ingestion.Spreadsheets;

namespace LossRun.Ingestion;

/// <summary>A file that was not turned into a graph, and why (never dropped silently).</summary>
public sealed record UnsupportedFile(string FileName, FileKind Kind, string Reason);

/// <summary>Whether a multi-page PDF went to the classifier (skip rate is reported in brief 08).</summary>
public sealed record ClassifierDecision(string DocumentId, bool Skipped, double HeaderResolution, string Reason);

/// <summary>One Content Understanding call, for the latency/usage report.</summary>
public sealed record CallMeasurement(string DocumentId, string AnalyzerId, string Stage, string OperationId, TimeSpan Latency, IReadOnlyList<UsageEvent> Usage,
    string Mode = "async");

public sealed class IngestionResult
{
    public string RunId { get; init; } = "";
    public List<DocumentGraph> Documents { get; } = [];
    public List<UnsupportedFile> Unsupported { get; } = [];

    /// <summary>One cost per uploaded (top-level or archive-member) document; bundle segments are attributed to their parent.</summary>
    public List<DocumentCost> Costs { get; } = [];
    public List<CallMeasurement> Calls { get; } = [];
    public List<ClassifierDecision> ClassifierDecisions { get; } = [];
}

/// <summary>
/// Brief 04 preprocessing: sniff → expand ZIPs → unlock PDFs → spreadsheets natively (no Azure call) or
/// PDFs/images through Content Understanding (layout, or the zero-shot classifier for multi-page bundles) → document
/// graph(s), raw results to Blob, one UsageEvent per CU meter.
/// </summary>
public sealed class IngestionPipeline(
    IContentUnderstandingService contentUnderstanding,
    ICostMeter costMeter,
    IRawResultStore rawResults,
    PriceTable prices,
    Glossary glossary,
    IngestionOptions options)
{
    public async Task<IngestionResult> IngestAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default)
    {
        var result = new IngestionResult { RunId = Guid.NewGuid().ToString("N") };
        var recorder = new InMemoryCostMeter();
        var meter = new CompositeCostMeter(recorder, costMeter);
        await IngestFileAsync(fileName, bytes, parentId: null, archivePath: null, result, meter, cancellationToken).ConfigureAwait(false);

        foreach (var root in result.Documents.Where(d => d.SourceFile.FirstPage is null).Select(d => d.DocumentId).Distinct())
        {
            var graph = result.Documents.First(d => d.DocumentId == root);
            result.Costs.Add(CostCalculator.Compute(root, result.RunId, PathOf(graph), recorder.Events, prices));
        }

        return result;
    }

    private async Task IngestFileAsync(string fileName, byte[] bytes, string? parentId, string? archivePath, IngestionResult result, ICostMeter meter,
        CancellationToken cancellationToken)
    {
        var kind = FileSniffer.Sniff(bytes, fileName);
        var source = new SourceFile
        {
            FileName = fileName,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            SizeBytes = bytes.Length,
            Kind = kind,
            ParentDocumentId = parentId,
            ArchivePath = archivePath,
        };
        // Content-addressed by default; scoped (e.g. per upload, brief 07) so the same file in two uploads gets two documents.
        var documentId = options.DocumentIdScope is { Length: > 0 } scope
            ? "doc-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{scope}:{source.Sha256}")))[..16]
            : "doc-" + source.Sha256[..16];

        switch (kind)
        {
            case FileKind.Zip:
                IReadOnlyList<ArchiveEntry> entries;
                try
                {
                    entries = ArchiveExpander.Expand(bytes, options.MaxArchiveDepth, options.MaxArchiveBytes);
                }
                catch (InvalidDataException e)
                {
                    result.Unsupported.Add(new UnsupportedFile(fileName, kind, e.Message));
                    return;
                }

                foreach (var entry in entries)
                {
                    await IngestFileAsync(Path.GetFileName(entry.Path), entry.Bytes, documentId, entry.Path, result, meter, cancellationToken).ConfigureAwait(false);
                }

                return;

            case var _ when FileSniffer.IsSpreadsheet(kind):
                try
                {
                    result.Documents.Add(SpreadsheetReader.Read(bytes, source, documentId, glossary, options.Passwords));
                }
                catch (ExcelDataReader.Exceptions.ExcelReaderException e)
                {
                    result.Unsupported.Add(new UnsupportedFile(fileName, kind, e.Message));
                }

                return;

            case FileKind.Pdf:
                var unlocked = PdfUnlocker.Unlock(bytes, options.Passwords);
                source.WasEncrypted = unlocked.WasEncrypted;
                if (!unlocked.Ok)
                {
                    result.Unsupported.Add(new UnsupportedFile(fileName, kind, unlocked.Error!));
                    return;
                }

                // Born-digital vs scanned decides OCR-aware routing (08b): CU OCRs every page, so word confidence cannot.
                source.TextLayer = FirstPageCheck.HasTextLayer(unlocked.Bytes!);
                source.ScanDpi = source.TextLayer == true ? null : FirstPageCheck.ScanDpi(unlocked.Bytes!);

                if (options.ClassifyBundles && unlocked.PageCount >= options.ClassifyWhenPagesAtLeast)
                {
                    var check = options.FirstPageCheck
                        ? FirstPageCheck.Evaluate(unlocked.Bytes!, glossary, options.AcceptThreshold)
                        : new FirstPageCheckResult(false, 0, "first-page check disabled");
                    result.ClassifierDecisions.Add(new ClassifierDecision(documentId, check.IsSingleLossRun, check.HeaderResolution, check.Reason));
                    if (check.IsSingleLossRun)
                    {
                        await LayoutAsync(unlocked.Bytes!, "application/pdf", source, documentId, result, meter, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await ClassifyAsync(unlocked.Bytes!, source, documentId, result, meter, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await LayoutAsync(unlocked.Bytes!, "application/pdf", source, documentId, result, meter, cancellationToken).ConfigureAwait(false);
                }

                return;

            case var _ when FileSniffer.IsImage(kind):
                await LayoutAsync(bytes, FileSniffer.ContentType(kind), source, documentId, result, meter, cancellationToken).ConfigureAwait(false);
                return;

            case FileKind.Docx:
                result.Unsupported.Add(new UnsupportedFile(fileName, kind, "Word documents are not in the intake scope (CU can read them; enable when needed)."));
                return;

            default:
                result.Unsupported.Add(new UnsupportedFile(fileName, kind, "Unrecognized file type (magic bytes and extension)."));
                return;
        }
    }

    private async Task LayoutAsync(byte[] bytes, string contentType, SourceFile source, string documentId, IngestionResult result, ICostMeter meter,
        CancellationToken cancellationToken)
    {
        var call = await CallAsync(options.LayoutAnalyzerId, "layout", bytes, contentType, documentId, result, meter, cancellationToken).ConfigureAwait(false);
        source.RawResultBlobPath = await rawResults.SaveAsync(documentId, "layout.json", call.RawJson, cancellationToken).ConfigureAwait(false);
        result.Documents.Add(CuResultMapper.Map(call.Root, documentId, source, options.LayoutAnalyzerId, glossary));
    }

    /// <summary>
    /// accept (≥ AcceptThreshold) | review | notLossRun (&lt; ReviewThreshold) for a classified loss-run segment (brief 04
    /// Answers 1). No table to resolve is no evidence against the classifier: narrative statements and scans CU read no
    /// table on are extracted (line fallback) and reviewed, not dropped (ADR 0009, brief 08 eval run).
    /// </summary>
    public static string SegmentDecision(bool hasTable, double derivedConfidence, IngestionOptions options) =>
        !hasTable ? "review"
        : derivedConfidence >= options.AcceptThreshold ? "accept"
        : derivedConfidence >= options.ReviewThreshold ? "review"
        : "notLossRun";

    /// <summary>
    /// Classifies and splits a bundle in one call. The classifier is based on prebuilt-document, so its result already
    /// carries the layout (pages, paragraphs, tables, words): loss-run segments become child graphs from the same result,
    /// with no second (billed) layout call.
    /// </summary>
    private async Task ClassifyAsync(byte[] bytes, SourceFile source, string documentId, IngestionResult result, ICostMeter meter,
        CancellationToken cancellationToken)
    {
        await contentUnderstanding.EnsureAnalyzerAsync(options.ClassifierAnalyzerId, cancellationToken).ConfigureAwait(false);
        var call = await CallAsync(options.ClassifierAnalyzerId, "classify", bytes, "application/pdf", documentId, result, meter, cancellationToken).ConfigureAwait(false);
        source.RawResultBlobPath = await rawResults.SaveAsync(documentId, "classifier.json", call.RawJson, cancellationToken).ConfigureAwait(false);

        var parent = CuResultMapper.Map(call.Root, documentId, source, options.ClassifierAnalyzerId, glossary);
        result.Documents.Add(parent);
        // OCR misreads headers on scans ("Accldent Dt"): there the resolution tolerates near-misses (brief 08d: a fax CU
        // classified as a loss run scored 0.40 on exact matching and was dropped).
        var scanned = source.TextLayer == false;
        var single = parent.Segments.Count == 1 && parent.Segments[0].StartPage == 1 && parent.Segments[0].EndPage >= parent.Pages.Count;
        foreach (var segment in parent.Segments)
        {
            // CU GA returns no segment confidence: derive one from the segment's best table (brief 04 Answers 1).
            var tables = parent.Tables.Where(t => t.Page >= segment.StartPage && t.Page <= segment.EndPage).ToList();
            segment.DerivedConfidence = tables.Select(t => scanned ? TolerantHeaderResolution(t, glossary) : HeaderResolution(t)).DefaultIfEmpty(0).Max();
            var hasTable = tables.Count > 0;
            segment.DerivedConfidenceMethod = (hasTable ? "header-resolution" : "header-resolution (no table)") + (scanned ? ", OCR-tolerant" : "");
            if (segment.Category == options.LossRunCategory)
            {
                segment.DerivedDecision = SegmentDecision(hasTable, segment.DerivedConfidence.Value, options);
                if (single && segment.DerivedDecision == "notLossRun")
                {
                    // The upload is this one document and CU calls it a loss run: review it rather than drop it.
                    segment.DerivedDecision = "review";
                    segment.DerivedConfidenceMethod += "; single-document upload kept for review";
                }
            }
            else if (single && segment.Category == options.OtherCategory && hasTable && segment.DerivedConfidence >= options.ReviewThreshold
                     && WordsPerPage(parent, segment) >= options.FallbackMinWordsPerPage)
            {
                // Fallback (brief 08d): CU said Other, but the only document's tables carry loss-run headers and the pages are
                // dense with text — a loss run CU did not recognise (a fax), reviewed rather than discarded.
                segment.DerivedDecision = "review";
                segment.DerivedConfidenceMethod += $"; fallback: CU category {segment.Category}, loss-run headers and text density";
            }
        }

        foreach (var segment in parent.Segments.Where(s => (s.Category == options.LossRunCategory || s.DerivedDecision == "review") && s.DerivedDecision != "notLossRun"))
        {
            var childSource = new SourceFile
            {
                FileName = source.FileName,
                Sha256 = source.Sha256,
                SizeBytes = source.SizeBytes,
                Kind = source.Kind,
                WasEncrypted = source.WasEncrypted,
                ParentDocumentId = documentId,
                ArchivePath = source.ArchivePath,
                FirstPage = segment.StartPage,
                LastPage = segment.EndPage,
                RawResultBlobPath = source.RawResultBlobPath,
                TextLayer = source.TextLayer,
                ScanDpi = source.ScanDpi,
            };
            var childId = $"{documentId}-p{segment.StartPage}-{segment.EndPage}";
            var child = CuResultMapper.Map(call.Root, childId, childSource, options.ClassifierAnalyzerId, glossary, segment.StartPage, segment.EndPage);
            segment.ChildDocumentId = childId;
            child.Segments = [segment]; // same object as the parent's, so the derived confidence/decision travel with it
            result.Documents.Add(child);
        }
    }

    private async Task<CuCallResult> CallAsync(string analyzerId, string stage, byte[] bytes, string contentType, string documentId, IngestionResult result,
        ICostMeter meter, CancellationToken cancellationToken)
    {
        var call = await contentUnderstanding.AnalyzeAsync(analyzerId, BinaryData.FromBytes(bytes), contentType, cancellationToken).ConfigureAwait(false);
        var events = CuUsage.ToEvents(call.Root, documentId, result.RunId, stage, analyzerId, options.Region, options.ModelDeploymentType, call.OperationId,
            DateTimeOffset.UtcNow);
        foreach (var usage in events)
        {
            await meter.RecordAsync(usage, cancellationToken).ConfigureAwait(false);
        }

        result.Calls.Add(new CallMeasurement(documentId, analyzerId, stage, call.OperationId, call.Latency, events, call.Mode));
        return call;
    }

    /// <summary>
    /// <see cref="HeaderResolution"/> for OCR text: a header that does not resolve exactly counts when it is a near-miss
    /// (normalized similarity ≥ 0.8) of a glossary alias. Used only to decide whether a scanned segment is a loss run;
    /// field mapping stays exact (replay resolves OCR headers against the spec, not the glossary).
    /// </summary>
    public static double TolerantHeaderResolution(GraphTable table, Glossary glossary)
    {
        var headers = table.HeaderTexts.Select((text, i) => (text, field: i < table.HeaderFields.Count ? table.HeaderFields[i] : null))
            .Where(h => h.text.Trim().Length > 0)
            .ToList();
        if (headers.Count == 0)
        {
            return 0;
        }

        var aliases = glossary.Fields.Values.SelectMany(f => f.Aliases).Select(a => CanonicalComparer.NormalizeText(a.Header)).Where(a => a.Length >= 3).Distinct().ToList();
        var resolved = headers.Count(h => h.field is not null || glossary.ResolveHeader(h.text) is not null
            || CanonicalComparer.NormalizeText(h.text) is { Length: >= 3 } key && aliases.Any(a => CanonicalComparer.TextSimilarity(key, a) >= 0.8));
        return Math.Round((double)resolved / headers.Count, 4);
    }

    private static double WordsPerPage(DocumentGraph graph, GraphSegment segment)
    {
        var pages = Math.Max(1, segment.EndPage - segment.StartPage + 1);
        return (double)graph.Words.Count(w => w.Page >= segment.StartPage && w.Page <= segment.EndPage) / pages;
    }

    /// <summary>Share of a table's non-empty header texts that resolve against the glossary.</summary>
    public static double HeaderResolution(GraphTable table)
    {
        var headers = table.HeaderTexts.Select((text, i) => (text, field: i < table.HeaderFields.Count ? table.HeaderFields[i] : null))
            .Where(h => h.text.Trim().Length > 0)
            .ToList();
        return headers.Count == 0 ? 0 : Math.Round((double)headers.Count(h => h.field is not null) / headers.Count, 4);
    }

    private static string PathOf(DocumentGraph graph) => graph.Engine == "spreadsheet-native" ? "spreadsheet-native" : $"cu:{graph.Engine}";
}
