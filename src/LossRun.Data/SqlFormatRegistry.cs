using LossRun.Contracts;
using LossRun.Formats;
using Microsoft.EntityFrameworkCore;

namespace LossRun.Data;

/// <summary>
/// Format memory with Azure SQL as the source (brief 09 §1 0006): specs in dbo.FormatVersion (immutable per version),
/// lifecycle columns on the same row, per-field counters in dbo.FormatFieldStats. Every publish is also written to
/// <paramref name="cache"/> (Blob), which keeps the centroids and the learned glossary. Formats served from a read-only
/// layer (<paramref name="readOnlySpecs"/>, the checked-in hand specs) are registered here on their first stats update,
/// so their counters and lifecycle (approve, retire) live in SQL too; the index leaves them to that layer.
/// </summary>
public sealed class SqlFormatRegistry(Func<LossRunDbContext> contexts, IFormatRegistry cache, IFormatRegistry? readOnlySpecs = null) : IFormatRegistry
{
    private const string ReadOnlyMarker = "read-only:";

    public async Task PublishAsync(CarrierFormat format, CancellationToken cancellationToken = default)
    {
        await using var db = contexts();
        if (await db.FormatVersions.AnyAsync(v => v.FormatId == format.FormatId && v.Version == format.Version, cancellationToken).ConfigureAwait(false))
        {
            throw new FormatAlreadyPublishedException(format.Ref);
        }

        if (await db.Formats.FindAsync([format.FormatId], cancellationToken).ConfigureAwait(false) is null)
        {
            db.Formats.Add(new FormatRow { Id = format.FormatId, CarrierName = format.CarrierName, FileKind = format.FileKind, CreatedUtc = format.CreatedAt.UtcDateTime });
        }

        db.FormatVersions.Add(Row(format));
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2627 or 2601 })
        {
            throw new FormatAlreadyPublishedException(format.Ref);
        }

        try
        {
            await cache.PublishAsync(format, cancellationToken).ConfigureAwait(false);
        }
        catch (FormatAlreadyPublishedException)
        {
            // the cache already holds it (backfill, or a publish retried after the SQL commit)
        }
    }

    public async Task<CarrierFormat?> GetAsync(string formatId, int? version = null, CancellationToken cancellationToken = default)
    {
        await using var db = contexts();
        var rows = db.FormatVersions.AsNoTracking().Where(v => v.FormatId == formatId);
        var json = await (version is { } n ? rows.Where(v => v.Version == n) : rows.OrderByDescending(v => v.Version)).Select(v => v.SpecJson)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return json is null ? null : FormatJson.Parse(json);
    }

    public async Task<IReadOnlyList<FormatIndexEntry>> GetIndexAsync(CancellationToken cancellationToken = default)
    {
        await using var db = contexts();
        var rows = await db.FormatVersions.AsNoTracking().Where(v => !v.CreatedBy.StartsWith(ReadOnlyMarker)).Join(db.Formats, v => v.FormatId, f => f.Id, (v, f) => new { v, f })
            .OrderBy(x => x.v.FormatId).ThenBy(x => x.v.Version).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(x => new FormatIndexEntry(x.v.FormatId, x.v.Version, x.f.CarrierName, x.f.FileKind, x.v.IdentityKey ?? "", x.v.HeaderKey ?? "",
            new DateTimeOffset(DateTime.SpecifyKind(x.v.CreatedUtc, DateTimeKind.Utc))))];
    }

    public Task<FormatCentroid?> GetCentroidAsync(string formatId, CancellationToken cancellationToken = default) => cache.GetCentroidAsync(formatId, cancellationToken);

    public Task SaveCentroidAsync(FormatCentroid centroid, CancellationToken cancellationToken = default) => cache.SaveCentroidAsync(centroid, cancellationToken);

    public async Task<FieldStats> GetStatsAsync(string formatId, CancellationToken cancellationToken = default)
    {
        await using var db = contexts();
        return await LoadStatsAsync(db, formatId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read-modify-write under an update lock on the Format row (the Blob ETag loop's equivalent).</summary>
    public async Task UpdateStatsAsync(string formatId, Action<FieldStats> update, CancellationToken cancellationToken = default)
    {
        await using var db = contexts();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var locked = await db.Formats.FromSqlInterpolated($"SELECT * FROM dbo.Format WITH (UPDLOCK, HOLDLOCK) WHERE Id = {formatId}").ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (locked.Count == 0)
            {
                await RegisterReadOnlyAsync(db, formatId, cancellationToken).ConfigureAwait(false);
            }

            var stats = await LoadStatsAsync(db, formatId, cancellationToken).ConfigureAwait(false);
            update(stats);
            if (stats.Embedding is { } hits && await db.Formats.FindAsync([formatId], cancellationToken).ConfigureAwait(false) is { } format)
            {
                (format.EmbeddingHits, format.EmbeddingMean, format.EmbeddingM2) = (hits.Count, hits.Mean, hits.M2);
            }

            var versions = await db.FormatVersions.Where(v => v.FormatId == formatId).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in versions)
            {
                if (stats.Lifecycle.TryGetValue(row.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), out var l))
                {
                    (row.Status, row.CleanReplays, row.ActivatedBy, row.ActivatedUtc, row.RetiredBy, row.RetiredUtc, row.RetiredReason) =
                        (l.Status, l.CleanReplays, l.ActivatedBy, l.ActivatedAt?.UtcDateTime, l.RetiredBy, l.RetiredAt?.UtcDateTime, l.RetiredReason);
                }
            }

            var fields = await db.FormatFieldStats.Where(f => f.FormatId == formatId).ToDictionaryAsync(f => f.FieldPath, cancellationToken).ConfigureAwait(false);
            foreach (var (path, stat) in stats.Fields)
            {
                if (!fields.TryGetValue(path, out var row))
                {
                    row = new FormatFieldStatsRow { FormatId = formatId, FieldPath = path };
                    db.FormatFieldStats.Add(row);
                }

                (row.SuccessCount, row.LastSeenUtc, row.LastFormatVersion) = (stat.SuccessCount, stat.LastSeen?.UtcDateTime, stat.LastFormatVersion);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public Task<LearnedGlossary> GetLearnedGlossaryAsync(CancellationToken cancellationToken = default) => cache.GetLearnedGlossaryAsync(cancellationToken);

    public Task AppendLearnedMappingsAsync(IReadOnlyList<LearnedMapping> mappings, CancellationToken cancellationToken = default) =>
        cache.AppendLearnedMappingsAsync(mappings, cancellationToken);

    /// <summary>Copies a spec and its stats from another registry (backfill), keeping the cache untouched.</summary>
    public async Task ImportAsync(CarrierFormat format, FieldStats stats, CancellationToken cancellationToken = default)
    {
        await using (var db = contexts())
        {
            if (await db.FormatVersions.AnyAsync(v => v.FormatId == format.FormatId && v.Version == format.Version, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (await db.Formats.FindAsync([format.FormatId], cancellationToken).ConfigureAwait(false) is null)
            {
                db.Formats.Add(new FormatRow { Id = format.FormatId, CarrierName = format.CarrierName, FileKind = format.FileKind, CreatedUtc = format.CreatedAt.UtcDateTime });
            }

            db.FormatVersions.Add(Row(format));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpdateStatsAsync(format.FormatId, s =>
        {
            foreach (var (version, lifecycle) in stats.Lifecycle)
            {
                s.Lifecycle[version] = lifecycle;
            }

            foreach (var (field, stat) in stats.Fields)
            {
                s.Fields[field] = stat;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A format only the read-only layer knows (a hand spec): its rows, marked so the index leaves it to that layer.</summary>
    private async Task RegisterReadOnlyAsync(LossRunDbContext db, string formatId, CancellationToken cancellationToken)
    {
        var versions = readOnlySpecs is null ? [] : (await readOnlySpecs.GetIndexAsync(cancellationToken).ConfigureAwait(false)).Where(e => e.FormatId == formatId).ToList();
        var first = versions.Count == 0 ? null : await readOnlySpecs!.GetAsync(formatId, versions.Min(v => v.Version), cancellationToken).ConfigureAwait(false);
        db.Formats.Add(new FormatRow
        {
            Id = formatId, CarrierName = first?.CarrierName ?? "", FileKind = first?.FileKind ?? "", CreatedUtc = (first?.CreatedAt ?? DateTimeOffset.UtcNow).UtcDateTime,
        });
        foreach (var entry in versions)
        {
            if (await readOnlySpecs!.GetAsync(formatId, entry.Version, cancellationToken).ConfigureAwait(false) is { } spec)
            {
                var row = Row(spec);
                row.CreatedBy = ReadOnlyMarker + spec.CreatedBy;
                db.FormatVersions.Add(row);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static FormatVersionRow Row(CarrierFormat format) => new()
    {
        FormatId = format.FormatId, Version = format.Version, SpecJson = FormatJson.Write(format), CreatedBy = format.CreatedBy, CreatedUtc = format.CreatedAt.UtcDateTime,
        Supersedes = format.Supersedes, VerificationGate = format.Learning?.VerificationGate, IdentityKey = format.Fingerprint.IdentityKey, HeaderKey = format.Fingerprint.HeaderKey,
        Status = format.Status ?? FormatLifecycle.Active,
    };

    private static async Task<FieldStats> LoadStatsAsync(LossRunDbContext db, string formatId, CancellationToken cancellationToken)
    {
        var stats = new FieldStats { FormatId = formatId };
        if (await db.Formats.AsNoTracking().Where(f => f.Id == formatId).Select(f => new { f.EmbeddingHits, f.EmbeddingMean, f.EmbeddingM2 }).SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false) is { EmbeddingHits: { } count } embedding)
        {
            stats.Embedding = new EmbeddingHits { Count = count, Mean = embedding.EmbeddingMean ?? 0, M2 = embedding.EmbeddingM2 ?? 0 };
        }

        foreach (var f in await db.FormatFieldStats.AsNoTracking().Where(f => f.FormatId == formatId).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            stats.Fields[f.FieldPath] = new FieldStat
            {
                SuccessCount = f.SuccessCount, LastSeen = f.LastSeenUtc is { } s ? new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)) : null,
                LastFormatVersion = f.LastFormatVersion,
            };
        }

        // Lifecycle entries exist once FormatLifecycle has initialized them (publish → InitializeAsync); a version without
        // one reads as active, exactly like a stats.json without the key.
        foreach (var v in await db.FormatVersions.AsNoTracking().Where(v => v.FormatId == formatId && (v.ActivatedBy != null || v.RetiredBy != null || v.Status != FormatLifecycle.Active || v.CleanReplays > 0))
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            stats.Lifecycle[v.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new VersionLifecycle
            {
                Status = v.Status, CleanReplays = v.CleanReplays, ActivatedBy = v.ActivatedBy, ActivatedAt = Utc(v.ActivatedUtc), RetiredBy = v.RetiredBy,
                RetiredAt = Utc(v.RetiredUtc), RetiredReason = v.RetiredReason,
            };
        }

        return stats;
    }

    private static DateTimeOffset? Utc(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;
}
