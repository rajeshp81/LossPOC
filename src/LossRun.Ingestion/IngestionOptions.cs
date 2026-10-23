namespace LossRun.Ingestion;

/// <summary>Configuration for preprocessing. Analyzer ids and model names are configuration, never literals in callers.</summary>
public sealed record IngestionOptions
{
    /// <summary>Content Understanding endpoint of the Foundry resource (Terraform output <c>content_understanding_endpoint</c>).</summary>
    /// <summary>Set by the host (Functions: <c>ContentUnderstanding__Endpoint</c>; CLI: <c>LOSSRUN_CU_ENDPOINT</c>); no environment is built in.</summary>
    public Uri? ContentUnderstandingEndpoint { get; init; }

    public string LayoutAnalyzerId { get; init; } = "prebuilt-layout";

    /// <summary>Custom classifier/splitter analyzer; its definition is checked in under Analyzers/{id}.json.</summary>
    public string ClassifierAnalyzerId { get; init; } = "lossrun_classifier_v2";

    /// <summary>PDFs with at least this many pages are treated as possible bundles and classified/split.</summary>
    public int ClassifyWhenPagesAtLeast { get; init; } = 2;

    /// <summary>Set false to skip classification (layout only), e.g. for a known single loss run.</summary>
    public bool ClassifyBundles { get; init; } = true;

    /// <summary>Skip the classifier when the free text-layer check says the PDF is one loss run (brief 04 Answers 3).</summary>
    public bool FirstPageCheck { get; init; } = true;

    /// <summary>Header-resolution ratio for the first-page check and for accepting a LossRun segment.</summary>
    public double AcceptThreshold { get; init; } = 0.8;

    /// <summary>Below this header-resolution ratio a "LossRun" segment is treated as not a loss run.</summary>
    public double ReviewThreshold { get; init; } = 0.5;

    /// <summary>Category whose segments become their own documents.</summary>
    public string LossRunCategory { get; init; } = "LossRun";

    /// <summary>The classifier's catch-all category; the only one the single-document fallback overrides (brief 08d).</summary>
    public string OtherCategory { get; init; } = "Other";

    /// <summary>Text density (OCR words per page) the single-document fallback requires: a loss-run table, not a cover page.</summary>
    public int FallbackMinWordsPerPage { get; init; } = 150;

    /// <summary>Passwords to try on encrypted PDFs and workbooks (from Key Vault via configuration; empty in tests).</summary>
    public IReadOnlyList<string> Passwords { get; init; } = [];

    /// <summary>Region of the Foundry resource, recorded on every UsageEvent.</summary>
    public string Region { get; init; } = "eastus2";

    /// <summary>Deployment type of the model deployments CU calls through the default aliases.</summary>
    public string ModelDeploymentType { get; init; } = "DataZoneStandard";

    /// <summary>When set, document ids hash this scope with the content (the API uses the upload id); null keeps them content-addressed.</summary>
    public string? DocumentIdScope { get; init; }

    public int MaxArchiveDepth { get; init; } = 3;
    public long MaxArchiveBytes { get; init; } = 200L * 1024 * 1024;
}
