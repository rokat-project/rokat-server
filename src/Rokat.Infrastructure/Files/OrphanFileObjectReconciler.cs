using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Observes metadata-free physical originals and retires them only after a persistent grace period and final ownership check.</summary>
public sealed class OrphanFileObjectReconciler(RokatDbContext database, IFileBlobStore storage)
{
    private const int BatchSize = 100;

    public async Task<OrphanReconciliationResult> PollAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (storage is not LocalFileBlobStore blobs) return new OrphanReconciliationResult(0, false, 0);
        var scan = blobs.ScanOwnedObjects();
        await RecordObservationsAsync(scan.Objects, now, ct);
        var days = await database.ServerSettings.AsNoTracking().Where(x => x.Id == 1)
            .Select(x => (int?)x.ServiceRetentionDays).SingleOrDefaultAsync(ct) ?? 1;
        var cutoff = DataRetentionPolicy.Cutoff(now, days);
        var candidates = await database.OrphanFileObjects.AsNoTracking().Where(x => x.FirstDetectedAt <= cutoff &&
                (x.RetryAfter == null || x.RetryAfter <= now))
            .OrderBy(x => x.FirstDetectedAt).ThenBy(x => x.StorageKey).Take(BatchSize)
            .Select(x => x.StorageKey).ToArrayAsync(ct);
        var removed = 0;
        var failures = 0;
        foreach (var key in candidates)
        {
            ct.ThrowIfCancellationRequested();
            // File creation publishes its durable identity under this same lease before committing physical bytes.
            using var reference = await FileReferenceGate.EnterAsync(ct);
            var orphan = await database.OrphanFileObjects.SingleOrDefaultAsync(x => x.StorageKey == key, ct);
            if (orphan is null) continue;
            try
            {
                if (await database.FileObjects.AsNoTracking().AnyAsync(x => x.StorageKey == key, ct))
                {
                    database.OrphanFileObjects.Remove(orphan);
                }
                else
                {
                    var current = blobs.ReadOwnedObject(key);
                    if (current is null)
                    {
                        database.OrphanFileObjects.Remove(orphan);
                    }
                    else
                    {
                        orphan.Observe(current.Size, current.LastWriteAt, now);
                        if (orphan.FirstDetectedAt <= cutoff)
                        {
                            var result = blobs.DeleteObservedOrphan(current);
                            if (result is OrphanObjectDeletion.Busy or OrphanObjectDeletion.Changed)
                            {
                                orphan.Defer(now);
                            }
                            else
                            {
                                if (result == OrphanObjectDeletion.Deleted) removed++;
                                database.OrphanFileObjects.Remove(orphan);
                            }
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                orphan.Defer(now);
                failures++;
            }

            using var writer = await SqliteWriteGate.EnterAsync(database, ct);
            await database.SaveChangesAsync(ct);
        }

        return new OrphanReconciliationResult(removed, !scan.Completed || candidates.Length == BatchSize, failures);
    }

    private async Task RecordObservationsAsync(IReadOnlyList<OwnedFileObject> objects, DateTimeOffset now,
        CancellationToken ct)
    {
        if (objects.Count == 0) return;
        var keys = objects.Select(x => x.StorageKey).ToArray();
        using var reference = await FileReferenceGate.EnterAsync(ct);
        using var writer = await SqliteWriteGate.EnterAsync(database, ct);
        await using var transaction = await database.Database.BeginTransactionAsync(ct);
        var owned = (await database.FileObjects.AsNoTracking().Where(x => keys.Contains(x.StorageKey))
            .Select(x => x.StorageKey).ToArrayAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var markers = await database.OrphanFileObjects.Where(x => keys.Contains(x.StorageKey))
            .ToDictionaryAsync(x => x.StorageKey, StringComparer.Ordinal, ct);
        foreach (var file in objects)
        {
            markers.TryGetValue(file.StorageKey, out var marker);
            if (owned.Contains(file.StorageKey))
            {
                if (marker is not null) database.OrphanFileObjects.Remove(marker);
                continue;
            }

            if (marker is null)
                database.OrphanFileObjects.Add(new OrphanFileObject(file.StorageKey, file.Size, file.LastWriteAt, now));
            else marker.Observe(file.Size, file.LastWriteAt, now);
        }

        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}

public sealed record OrphanReconciliationResult(int DeletedOriginals, bool MoreWork, int UnavailableObjects);
