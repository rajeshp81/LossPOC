using System.Security.Cryptography;
using System.Text.Json;
using LossRun.Contracts;

namespace LossRun.Evaluation;

public sealed record SealedEntry(string Id, string File, string Sha256, string Carrier, string InputType, IReadOnlyList<string> Strata);

public sealed record SealManifest(string Protocol, int Seed, DateTimeOffset SealedAt, string CorpusGeneratorVersion, int? CorpusSeed, IReadOnlyList<SealedEntry> Tuning,
    IReadOnlyList<SealedEntry> Blind, string BlindManifestSha256);

/// <summary>
/// <c>lossrun eval seal</c> (brief 08 §4; research A4): splits a corpus into a tuning set released to every entrant and a
/// blind set held by the insurer, stratified by carrier × input type × edge case, and records a SHA-256 per blind file
/// plus a hash over the blind list so nobody can swap documents after sealing.
/// </summary>
public static class Sealing
{
    public static int Seal(string corpusDir, string outDir, int tuningSize, int seed)
    {
        var sealedManifest = Split(corpusDir, tuningSize, seed);
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, "seal-manifest.json"), JsonSerializer.Serialize(sealedManifest, new JsonSerializerOptions(CanonicalJson.Options) { WriteIndented = true }));
        var protocol = EvalRunner.FindUp("docs/evaluation") is { } docs ? Path.Combine(docs, "scoring-protocol.md") : null;
        if (protocol is not null && File.Exists(protocol))
        {
            File.Copy(protocol, Path.Combine(outDir, "scoring-protocol.md"), overwrite: true);
        }

        Console.WriteLine($"sealed: {sealedManifest.Tuning.Count} tuning, {sealedManifest.Blind.Count} blind; blind manifest sha256 {sealedManifest.BlindManifestSha256}");
        return 0;
    }

    public static SealManifest Split(string corpusDir, int tuningSize, int seed)
    {
        var manifest = CorpusManifest.Load(corpusDir);
        var random = new Random(seed);

        // The unit is the logical document: every rendering of it goes to the same side, so a blind scan is never a
        // rendering of a tuning native. Strata are carrier × input-type set × edge case; each gets a share of the
        // tuning files proportional to its files (largest remainder over logical documents), at least one logical
        // document when the stratum has two or more.
        var logical = manifest.Entries.GroupBy(e => e.LogicalId).Select(g => g.ToList()).ToList();
        var strata = logical.GroupBy(l => (l[0].Carrier, Inputs: string.Join("+", l.Select(e => e.InputType).Order(StringComparer.Ordinal)), Edge: l[0].Strata.FirstOrDefault() ?? "none"))
            .OrderBy(g => g.Key).ToList();
        var filesPerDoc = (double)manifest.Entries.Count / logical.Count;
        var targetDocs = (int)Math.Round(tuningSize / filesPerDoc);
        var quotas = strata.Select(g => (Group: g, Exact: (double)g.Sum(l => l.Count) * tuningSize / manifest.Entries.Count / (g.Sum(l => l.Count) / (double)g.Count()))).ToList();
        var allocation = quotas.ToDictionary(q => q.Group.Key, q => Math.Min(q.Group.Count() - (q.Group.Count() >= 2 ? 1 : 0), Math.Max(q.Group.Count() >= 2 ? 1 : 0, (int)q.Exact)));
        var remaining = targetDocs - allocation.Values.Sum();
        foreach (var q in quotas.OrderByDescending(q => q.Exact - Math.Floor(q.Exact)).ThenBy(q => q.Group.Key))
        {
            if (remaining <= 0)
            {
                break;
            }

            if (allocation[q.Group.Key] < q.Group.Count() - 1)
            {
                allocation[q.Group.Key]++;
                remaining--;
            }
        }

        var tuningLogical = strata.SelectMany(g => g.OrderBy(l => l[0].LogicalId, StringComparer.Ordinal).OrderBy(_ => random.Next()).Take(allocation[g.Key]))
            .Select(l => l[0].LogicalId).ToHashSet();
        var tuning = manifest.Entries.Where(e => tuningLogical.Contains(e.LogicalId)).ToList();
        var blind = manifest.Entries.Where(e => !tuningLogical.Contains(e.LogicalId)).ToList();
        SealedEntry Sealed(ManifestEntry e) => new(e.Id, e.File, e.Sha256, e.Carrier, e.InputType, e.Strata);
        var blindSealed = blind.Select(Sealed).ToList();
        var blindHash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", blindSealed.Select(b => $"{b.File} {b.Sha256}")))));
        return new SealManifest("docs/evaluation/scoring-protocol.md", seed, DateTimeOffset.UtcNow, manifest.GeneratorVersion, manifest.Seed, [.. tuning.Select(Sealed)], blindSealed,
            blindHash);
    }

    public static SealManifest Load(string sealPath) =>
        JsonSerializer.Deserialize<SealManifest>(File.ReadAllText(sealPath), CanonicalJson.Options) ?? throw new InvalidDataException($"not a seal manifest: {sealPath}");

    /// <summary><c>lossrun eval verify</c>: 0 when every blind file still matches its sealed hash, else 1 and the files that do not.</summary>
    public static int VerifyCommand(string corpusDir, string sealPath)
    {
        var seal = Load(sealPath);
        var broken = Verify(corpusDir, seal);
        if (broken.Count == 0)
        {
            Console.WriteLine($"seal verified: {seal.Blind.Count} blind file(s) match; blind manifest sha256 {seal.BlindManifestSha256}");
            return 0;
        }

        Console.Error.WriteLine($"SEAL BROKEN: {broken.Count} blind file(s) missing or changed since sealing — do not run or score (docs/operations/blind-run.md, section 6):");
        foreach (var file in broken)
        {
            Console.Error.WriteLine("  " + file);
        }

        return 1;
    }

    /// <summary>Verifies blind files against the seal (before scoring an entrant's results).</summary>
    public static IReadOnlyList<string> Verify(string corpusDir, SealManifest seal) =>
        [.. seal.Blind.Where(b => !File.Exists(CorpusManifest.DocumentPath(corpusDir, b.File))
            || Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(CorpusManifest.DocumentPath(corpusDir, b.File)))) != b.Sha256).Select(b => b.File)];
}
