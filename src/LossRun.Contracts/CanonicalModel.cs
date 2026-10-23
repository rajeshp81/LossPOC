namespace LossRun.Contracts;

// Canonical loss run model. Mirrors docs/evaluation/canonical-schema.json property for property;
// LossRun.Contracts.Tests fails if the two drift. Serialize with CanonicalJson.Options.

public sealed class LossRunDocument
{
    public string SchemaVersion { get; set; } = CanonicalData.SchemaVersion;
    public string DocumentId { get; set; } = "";
    public string? CarrierName { get; set; }
    public string? TpaName { get; set; }
    public string? InsuredName { get; set; }
    public string? LineOfBusiness { get; set; }
    public string? JurisdictionState { get; set; }
    public DateOnly? ValuationDate { get; set; }
    public DateOnly? ReportRunDate { get; set; }
    public bool NoLossesStatement { get; set; }
    public ExpenseTreatment ExpenseTreatment { get; set; } = ExpenseTreatment.Unknown;
    public List<PolicyPeriod> PolicyPeriods { get; set; } = [];
    public Totals? ReportTotals { get; set; }

    /// <summary>Per-value lineage keyed by canonical field path, e.g. <c>policyPeriods[0].claims[2].indemnity.paid</c>.</summary>
    public Dictionary<string, LineageRecord>? Lineage { get; set; }
}

public sealed class PolicyPeriod
{
    public string? PolicyNumber { get; set; }
    public string? CarrierName { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public DateOnly? ExpirationDate { get; set; }
    public DetailLevel DetailLevel { get; set; } = DetailLevel.Claims;
    public List<Claim> Claims { get; set; } = [];
    public Totals? Subtotals { get; set; }
}

public sealed class Claim
{
    public string? ClaimNumber { get; set; }
    public string? ClaimantName { get; set; }
    public DateOnly? DateOfInjury { get; set; }
    public DateOnly? DateReported { get; set; }
    public DateOnly? DateClosed { get; set; }

    /// <summary>The claimant's last day worked, when the carrier prints it (post-termination CT; report 10 answer 1).</summary>
    public DateOnly? LastDayWorked { get; set; }
    public ClaimStatus? Status { get; set; }
    public string? RawStatus { get; set; }
    public ClaimType? ClaimType { get; set; }
    public string? InjuryTypeCode { get; set; }
    public string? TypeOfLossCode { get; set; }
    public bool? CumulativeTrauma { get; set; }
    public CodedValue? NatureOfInjury { get; set; }
    public CodedValue? CauseOfInjury { get; set; }
    public CodedValue? PartOfBody { get; set; }
    public string? AccidentDescription { get; set; }
    public bool? LitigationFlag { get; set; }
    public string? JurisdictionState { get; set; }
    public string? ClassCode { get; set; }
    public string? LineOfBusiness { get; set; }
    public MoneyTriplet? Indemnity { get; set; }
    public MoneyTriplet? Medical { get; set; }
    public MoneyTriplet? Expense { get; set; }
    public MoneyTriplet? Total { get; set; }
    public decimal? RecoverySubrogation { get; set; }
    public decimal? NetIncurred { get; set; }
}

public sealed class MoneyTriplet
{
    public decimal? Paid { get; set; }
    public decimal? Reserve { get; set; }
    public decimal? Incurred { get; set; }

    public MoneyTriplet() { }

    public MoneyTriplet(decimal? paid, decimal? reserve, decimal? incurred)
    {
        Paid = paid;
        Reserve = reserve;
        Incurred = incurred;
    }
}

public sealed class CodedValue
{
    public string? Code { get; set; }
    public string? Text { get; set; }
    public string? CodeSystem { get; set; }
}

public sealed class Totals
{
    public int? ClaimCount { get; set; }
    public int? OpenCount { get; set; }
    public int? ClosedCount { get; set; }
    public MoneyTriplet? Indemnity { get; set; }
    public MoneyTriplet? Medical { get; set; }
    public MoneyTriplet? Expense { get; set; }
    public MoneyTriplet? Total { get; set; }
    public decimal? RecoverySubrogation { get; set; }
}

public sealed class LineageRecord
{
    public string DocumentId { get; set; } = "";
    public int? Page { get; set; }
    public List<double>? Polygon { get; set; }
    public string? Sheet { get; set; }
    public string? Cell { get; set; }
    public string? SourceText { get; set; }

    /// <summary>replay | derived | spec | learn | delta | manual.</summary>
    public string? Extractor { get; set; }
    public string? FormatId { get; set; }
    public string? FormatVersion { get; set; }
    public string? Model { get; set; }
    public string? PromptVersion { get; set; }
    public double? Confidence { get; set; }
}

public enum ClaimStatus
{
    Open,
    Closed,
    Reopened,
}

public enum ClaimType
{
    MedicalOnly,
    Indemnity,
    Unknown,
}

/// <summary>How the run treats expense/ALAE (set from the carrier format spec).</summary>
public enum ExpenseTreatment
{
    Separate,
    MergedIntoMedical,
    Excluded,
    Unknown,
}

/// <summary>Whether a policy period lists claim rows or only totals.</summary>
public enum DetailLevel
{
    Claims,
    SummaryOnly,
}
