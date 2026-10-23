using System.Text.Json;

namespace LossRun.Contracts;

// Typed views of docs/evaluation/glossary.json and code-sets.json.

public sealed class Glossary
{
    public string GlossaryVersion { get; set; } = "";
    public string SchemaVersion { get; set; } = "";
    public Dictionary<string, string> Sources { get; set; } = [];
    public Dictionary<string, GlossaryField> Fields { get; set; } = [];
    public CompositeHeaders CompositeHeaders { get; set; } = new();
    public List<CarrierProvenance> CarrierProvenance { get; set; } = [];

    /// <summary>
    /// Header mappings learned and verified by the learn path (sidecar <c>formats/glossary-learned.json</c>, never the
    /// checked-in seed). Consulted only after the seed fails to resolve a header.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<LearnedMapping> Learned { get; private set; } = [];

    /// <summary>The same seed glossary with learned mappings attached (the seed itself is never modified).</summary>
    public Glossary WithLearned(IEnumerable<LearnedMapping> learned)
    {
        var copy = (Glossary)MemberwiseClone();
        copy.Learned = learned.ToList();
        return copy;
    }

    /// <summary>
    /// Maps a printed value of an enumerated field (e.g. "Re-opened" for <c>claim.status</c>) to its canonical value,
    /// using the glossary's valueAliases. Matching is case- and punctuation-insensitive. Returns null when unmapped.
    /// </summary>
    public string? ResolveValue(string canonicalField, string? printed)
    {
        if (printed is null || !Fields.TryGetValue(canonicalField, out var field) || field.ValueAliases is null)
        {
            return null;
        }

        var key = CanonicalComparer.NormalizeText(printed);
        foreach (var (canonical, aliases) in field.ValueAliases)
        {
            if (CanonicalComparer.NormalizeText(canonical) == key
                || aliases.Any(a => CanonicalComparer.NormalizeText(a.Value) == key))
            {
                return canonical;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a printed column header to a canonical field without a model call: (1) exact alias match after
    /// normalization (highest-confidence alias wins); (2) composite headers — one component word plus one measure word
    /// (e.g. "Ind Paid", "Indemnity | Paid" composed from stacked headers) → <c>claim.{component}.{measure}</c>;
    /// a measure word alone → <c>claim.total.{measure}</c>. Returns null when unresolved.
    /// </summary>
    public HeaderMatch? ResolveHeader(string? header)
    {
        if (ResolveSeedHeader(header) is { } seed)
        {
            return seed;
        }

        var key = CanonicalComparer.NormalizeText(header);
        var learned = key.Length == 0 ? null : Learned.Where(l => CanonicalComparer.NormalizeText(l.Header) == key).OrderByDescending(l => l.Confidence).FirstOrDefault();
        return learned is null ? null : new HeaderMatch(learned.CanonicalField, learned.Confidence, "learned");
    }

    private HeaderMatch? ResolveSeedHeader(string? header)
    {
        var key = CanonicalComparer.NormalizeText(header);
        if (key.Length == 0)
        {
            return null;
        }

        var exact = Fields
            .SelectMany(f => f.Value.Aliases.Select(a => (Field: f.Key, Alias: a)))
            .Where(x => CanonicalComparer.NormalizeText(x.Alias.Header) == key)
            .OrderByDescending(x => x.Alias.Confidence)
            .FirstOrDefault();
        if (exact.Field is not null)
        {
            return new HeaderMatch(exact.Field, exact.Alias.Confidence, "alias");
        }

        var padded = $" {key} ";
        static (string Name, double Confidence)? Find(string padded, Dictionary<string, List<WordAlias>> words) =>
            words.SelectMany(w => w.Value.Select(a => (Name: w.Key, a.Word, a.Confidence)))
                .Where(w => padded.Contains($" {CanonicalComparer.NormalizeText(w.Word)} ", StringComparison.Ordinal))
                .OrderByDescending(w => CanonicalComparer.NormalizeText(w.Word).Length)
                .ThenByDescending(w => w.Confidence)
                .Select(w => ((string, double)?)(w.Name, w.Confidence))
                .FirstOrDefault();

        var measure = Find(padded, CompositeHeaders.Measures);
        if (measure is null)
        {
            return null;
        }

        var component = Find(padded, CompositeHeaders.Components);
        if (component is { } c)
        {
            return new HeaderMatch($"claim.{c.Name}.{measure.Value.Name}", Math.Min(c.Confidence, measure.Value.Confidence), "composite");
        }

        // A measure word alone means the total — but only when nothing else is printed ("Exp Paid" with an unknown
        // component must stay unresolved rather than be guessed as the total).
        var measureWords = CompositeHeaders.Measures[measure.Value.Name].Select(w => CanonicalComparer.NormalizeText(w.Word)).ToList();
        var leftover = key.Split(' ').Where(t => t is not ("total" or "to" or "date" or "amount" or "amt") && !measureWords.Any(m => m.Split(' ').Contains(t)));
        return leftover.Any() ? null : new HeaderMatch($"claim.total.{measure.Value.Name}", measure.Value.Confidence * 0.8, "measure-only");
    }
}

/// <param name="Field">Canonical glossary field, e.g. <c>claim.indemnity.paid</c>.</param>
/// <param name="Confidence">Prior confidence of the match.</param>
/// <param name="Method">alias | composite | measure-only | learned.</param>
public sealed record HeaderMatch(string Field, double Confidence, string Method);

/// <summary>Sidecar <c>formats/glossary-learned.json</c>: append-only learned header mappings (glossary.json learnedMappingShape).</summary>
public sealed class LearnedGlossary
{
    public const string CurrentVersion = "glossary-learned-0.1.0";

    public string SidecarVersion { get; set; } = CurrentVersion;
    public List<LearnedMapping> Mappings { get; set; } = [];
}

public sealed class LearnedMapping
{
    public string Header { get; set; } = "";
    public string CanonicalField { get; set; } = "";
    public string CarrierName { get; set; } = "";
    public string FormatId { get; set; } = "";
    public string FormatVersion { get; set; } = "";
    public LearnedBy LearnedBy { get; set; } = new();
    public string? ReviewedBy { get; set; }
    public double Confidence { get; set; }
    public string FirstSeenDocumentId { get; set; } = "";
    public DateTimeOffset FirstSeenUtc { get; set; }
}

public sealed class LearnedBy
{
    public string Model { get; set; } = "";
    public string? ModelVersion { get; set; }
    public string PromptVersion { get; set; } = "";
}

public sealed class GlossaryField
{
    public List<HeaderAlias> Aliases { get; set; } = [];
    public Dictionary<string, List<ValueAlias>>? ValueAliases { get; set; }
}

public sealed class HeaderAlias
{
    public string Header { get; set; } = "";
    public string Source { get; set; } = "";
    public double Confidence { get; set; }
    public string? Note { get; set; }
}

public sealed class ValueAlias
{
    public string Value { get; set; } = "";
    public string Source { get; set; } = "";
    public double Confidence { get; set; }
    public string? Note { get; set; }
}

public sealed class CompositeHeaders
{
    public string? Description { get; set; }
    public Dictionary<string, List<WordAlias>> Components { get; set; } = [];
    public Dictionary<string, List<WordAlias>> Measures { get; set; } = [];
}

public sealed class WordAlias
{
    public string Word { get; set; } = "";
    public string Source { get; set; } = "";
    public double Confidence { get; set; }
    public string? Note { get; set; }
}

public sealed class CarrierProvenance
{
    public string CarrierId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Note { get; set; }
    public List<JsonElement> LearnedMappings { get; set; } = [];
}

public sealed class CodeSets
{
    public string CodeSetsVersion { get; set; } = "";
    public Dictionary<string, CodeTable> Tables { get; set; } = [];

    /// <summary>Code width for a code system (left-zero padding), or null when the system is unknown.</summary>
    public int? CodeWidth(string? codeSystem) =>
        codeSystem is not null && Tables.TryGetValue(codeSystem, out var table) ? table.CodeWidth : null;
}

public sealed class CodeTable
{
    public string System { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public int CodeWidth { get; set; }
    public string Source { get; set; } = "";
    public string? SourceUrl { get; set; }
    public DateOnly? RetrievedOn { get; set; }
    public string Completeness { get; set; } = "";
    public string? CompletenessNote { get; set; }
    public List<CodeGroup>? Groups { get; set; }
    public List<CodeEntry> Codes { get; set; } = [];
}

public sealed class CodeGroup
{
    public string Name { get; set; } = "";
    public string? From { get; set; }
    public string? To { get; set; }
    public List<string>? Codes { get; set; }
    public bool? CumulativeTrauma { get; set; }
}

public sealed class CodeEntry
{
    public string Code { get; set; } = "";
    public string? Description { get; set; }
    public string? Group { get; set; }
    public string? ClaimType { get; set; }
    public string? Status { get; set; }
    public bool? CumulativeTrauma { get; set; }
    public bool? Subrogation { get; set; }
    public bool? Verified { get; set; }
    public string? Note { get; set; }
}
