using System.Globalization;
using System.Text;
using System.Text.Json;
using LossRun.Contracts;

namespace LossRun.Evaluation;

/// <summary>One claim row of the insurer's keyed archive (the "silver" truth of research A1).</summary>
public sealed record KeyedClaim(string Carrier, string PolicyNumber, string ClaimNumber, DateOnly? DateOfInjury, DateOnly? ValuationDate, decimal? IndemnityPaid,
    decimal? IndemnityReserve, decimal? MedicalPaid, decimal? MedicalReserve, decimal? ExpensePaid, decimal? TotalIncurred);

/// <param name="Status">matched | archive-only (keyed claim not extracted) | extracted-only (extracted claim not in the archive).</param>
/// <param name="AmountsComparable">Amounts are compared only when the archive's valuation date equals the loss run's.</param>
/// <param name="Extracted">The extracted claim in the archive's shape (matched and extracted-only rows): the workbook shows it next to the archive.</param>
public sealed record AlignedClaim(string Status, string Key, string? Document, bool AmountsComparable, IReadOnlyList<string> Disagreements, KeyedClaim? Archive,
    KeyedClaim? Extracted = null);

/// <summary>
/// <c>lossrun eval align</c> (brief 08 §4; research A1): aligns extracted claims to a keyed archive on (normalized claim
/// number, DOI, policy number, carrier). Amounts are only usable as truth when the archive row's valuation date equals
/// the document's; everything else is emitted as a disagreement list for adjudication. Ready for the client archive;
/// tested here on synthetic keyed data.
/// </summary>
public static class Alignment
{
    private static readonly string[] Header =
        ["carrier", "policy_number", "claim_number", "date_of_injury", "valuation_date", "indemnity_paid", "indemnity_reserve", "medical_paid", "medical_reserve", "expense_paid",
         "total_incurred"];

    /// <param name="documentFilter">Optional regex on result ids (e.g. one rendering per logical document).</param>
    /// <param name="corpusDir">The corpus: the adjudication workbook names documents by their file (else by id).</param>
    public static int Run(string archiveCsv, string resultsDir, string outDir, string? documentFilter = null, string? corpusDir = null)
    {
        var archive = ReadArchive(File.ReadAllText(archiveCsv));
        var filter = documentFilter is null ? null : new System.Text.RegularExpressions.Regex(documentFilter);
        var extracted = Directory.GetFiles(Path.Combine(resultsDir, "docs"), "*.json").Where(f => filter is null || filter.IsMatch(Path.GetFileNameWithoutExtension(f)))
            .Select(f => JsonSerializer.Deserialize<RunResult>(File.ReadAllText(f), CanonicalJson.Options)!)
            .SelectMany(r => r.Documents.Where(d => d.Document is not null).Select(d => (r.Id, d.Document!)))
            .ToList();
        var aligned = Align(archive, extracted);
        Directory.CreateDirectory(outDir);
        var csv = new StringBuilder("status,key,document,amounts_comparable,disagreements\n");
        foreach (var a in aligned)
        {
            csv.AppendLine(CultureInfo.InvariantCulture, $"{a.Status},{a.Key},{a.Document},{a.AmountsComparable},\"{string.Join("; ", a.Disagreements)}\"");
        }

        File.WriteAllText(Path.Combine(outDir, "aligned.csv"), csv.ToString());

        // The evaluator's file (brief 14 follow-up): raw values side by side, a decision per row, no normalized keys in view.
        var ids = Directory.GetFiles(Path.Combine(resultsDir, "docs"), "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList();
        var files = corpusDir is null ? ids.ToDictionary(i => i, i => i, StringComparer.Ordinal)
            : CorpusManifest.Load(corpusDir).Entries.Where(e => ids.Contains(e.Id)).ToDictionary(e => e.Id, e => e.File, StringComparer.Ordinal);
        AdjudicationWorkbook.Write(Path.Combine(outDir, "adjudication.xlsx"), aligned, files);
        Console.WriteLine($"adjudication.xlsx: {aligned.Count(AdjudicationWorkbook.NeedsDecision)} row(s) for the evaluator");
        Console.WriteLine($"aligned {aligned.Count(a => a.Status == "matched")} · archive-only {aligned.Count(a => a.Status == "archive-only")} · " +
            $"extracted-only {aligned.Count(a => a.Status == "extracted-only")} · disagreements {aligned.Count(a => a.Disagreements.Count > 0)}");
        return 0;
    }

    public static List<KeyedClaim> ReadArchive(string csv)
    {
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var columns = lines[0].Split(',');
        int Col(string name) => System.Array.IndexOf(columns, name);
        return [.. lines.Skip(1).Select(l => l.Split(',')).Select(c => new KeyedClaim(c[Col("carrier")], c[Col("policy_number")], c[Col("claim_number")],
            CanonicalComparer.NormalizeDate(c[Col("date_of_injury")]), CanonicalComparer.NormalizeDate(c[Col("valuation_date")]),
            CanonicalComparer.NormalizeCurrency(c[Col("indemnity_paid")]), CanonicalComparer.NormalizeCurrency(c[Col("indemnity_reserve")]),
            CanonicalComparer.NormalizeCurrency(c[Col("medical_paid")]), CanonicalComparer.NormalizeCurrency(c[Col("medical_reserve")]),
            CanonicalComparer.NormalizeCurrency(c[Col("expense_paid")]), CanonicalComparer.NormalizeCurrency(c[Col("total_incurred")])))];
    }

    public static string WriteArchive(IEnumerable<KeyedClaim> claims)
    {
        static string M(decimal? m) => m?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";
        static string D(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        var sb = new StringBuilder(string.Join(",", Header) + "\n");
        foreach (var c in claims)
        {
            sb.AppendLine(string.Join(",", c.Carrier, c.PolicyNumber, c.ClaimNumber, D(c.DateOfInjury), D(c.ValuationDate), M(c.IndemnityPaid), M(c.IndemnityReserve),
                M(c.MedicalPaid), M(c.MedicalReserve), M(c.ExpensePaid), M(c.TotalIncurred)));
        }

        return sb.ToString();
    }

    /// <summary>An extracted claim in the archive's shape (what the document printed, as read).</summary>
    public static KeyedClaim AsKeyed(LossRunDocument doc, PolicyPeriod period, Claim claim) =>
        new(doc.CarrierName ?? "", period.PolicyNumber ?? "", claim.ClaimNumber ?? "", claim.DateOfInjury, doc.ValuationDate, claim.Indemnity?.Paid, claim.Indemnity?.Reserve,
            claim.Medical?.Paid, claim.Medical?.Reserve, claim.Expense?.Paid, claim.Total?.Incurred);

    /// <summary>The alignment key of an archive row (the <c>key</c> column of aligned.csv).</summary>
    public static string KeyOf(KeyedClaim k) => Key(k.Carrier, k.PolicyNumber, k.ClaimNumber, k.DateOfInjury);

    private static string Key(string? carrier, string? policy, string? claim, DateOnly? doi) =>
        $"{CanonicalComparer.NormalizeText(carrier)}|{CanonicalComparer.NormalizeText(policy)}|{CanonicalComparer.NormalizeClaimNumber(claim)}|{doi:yyyy-MM-dd}";

    public static List<AlignedClaim> Align(IReadOnlyList<KeyedClaim> archive, IReadOnlyList<(string Document, LossRunDocument Extracted)> documents)
    {
        // The same claim can arrive in several documents (renderings, a later loss run): the first one is aligned.
        var extracted = documents.SelectMany(d => d.Extracted.PolicyPeriods.SelectMany(p => p.Claims.Select(c => (d.Document, Doc: d.Extracted, Period: p, Claim: c))))
            .GroupBy(x => Key(x.Doc.CarrierName, x.Period.PolicyNumber, x.Claim.ClaimNumber, x.Claim.DateOfInjury)).ToDictionary(g => g.Key, g => g.First());
        var result = new List<AlignedClaim>();
        var seen = new HashSet<string>();
        foreach (var keyed in archive)
        {
            var key = Key(keyed.Carrier, keyed.PolicyNumber, keyed.ClaimNumber, keyed.DateOfInjury);
            if (!extracted.TryGetValue(key, out var x))
            {
                result.Add(new AlignedClaim("archive-only", key, null, false, [], keyed));
                continue;
            }

            seen.Add(key);
            var comparable = keyed.ValuationDate is not null && keyed.ValuationDate == x.Doc.ValuationDate;
            var disagreements = new List<string>();
            if (comparable)
            {
                void Compare(string field, decimal? archived, decimal? read)
                {
                    if (!CanonicalComparer.Default.Compare(FieldKind.Currency, archived?.ToString(CultureInfo.InvariantCulture), read?.ToString(CultureInfo.InvariantCulture)).Match)
                    {
                        disagreements.Add($"{field}: archive {archived} vs extracted {read}");
                    }
                }

                Compare("indemnity.paid", keyed.IndemnityPaid, x.Claim.Indemnity?.Paid);
                Compare("indemnity.reserve", keyed.IndemnityReserve, x.Claim.Indemnity?.Reserve);
                Compare("medical.paid", keyed.MedicalPaid, x.Claim.Medical?.Paid);
                Compare("medical.reserve", keyed.MedicalReserve, x.Claim.Medical?.Reserve);
                Compare("expense.paid", keyed.ExpensePaid, x.Claim.Expense?.Paid);
                Compare("total.incurred", keyed.TotalIncurred, x.Claim.Total?.Incurred);
            }

            result.Add(new AlignedClaim("matched", key, x.Document, comparable, disagreements, keyed, AsKeyed(x.Doc, x.Period, x.Claim)));
        }

        result.AddRange(extracted.Where(e => !seen.Contains(e.Key))
            .Select(e => new AlignedClaim("extracted-only", e.Key, e.Value.Document, false, [], null, AsKeyed(e.Value.Doc, e.Value.Period, e.Value.Claim))));
        return result;
    }
}
