using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Persists deletion intent and completion so failed physical cleanup remains recoverable by the file worker.</summary>
public sealed class EfUnreferencedFileStore(RokatDbContext database, TimeProvider? clock = null) : IUnreferencedFileStore
{
    public Task<Guid[]> ReadDeletionCandidatesAsync(DateTimeOffset cutoff, int offset, int limit, CancellationToken ct)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        return FileObjectReferences.Unreferenced(database, now).AsNoTracking().Where(file =>
                file.State == FileObjectState.Deleting ||
                ((file.State == FileObjectState.Ready || file.State == FileObjectState.Completing) &&
                 file.CreatedAt <= cutoff))
            .OrderBy(file => file.FileId).Skip(offset).Take(limit).Select(file => file.FileId).ToArrayAsync(ct);
    }

    public async Task<FileCleanupCandidate?> BeginDeletionAsync(Guid fileId, DateTimeOffset at, CancellationToken ct)
    {
        using var referenceLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        // A query returns an existing tracked instance without refreshing its values. Reload only those
        // instances, and release files loaded by cleanup so repeated saves do not scan an entire catalog.
        var existing = database.FileObjects.Local.FindEntry(fileId);
        var file = await FileObjectReferences.Unreferenced(database, at)
            .SingleOrDefaultAsync(x => x.FileId == fileId, ct);
        if (file is null) return null;
        if (existing is not null) await existing.ReloadAsync(ct);
        if (existing is { State: not EntityState.Unchanged } || file.State == FileObjectState.Deleted) return null;
        file.MarkDeleting(at);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (existing is null) database.Entry(file).State = EntityState.Detached;
        return new FileCleanupCandidate(file.StorageKey, file.PreviewStorageKey);
    }

    public async Task CompleteDeletionAsync(Guid fileId, DateTimeOffset at, CancellationToken ct)
    {
        using var referenceLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        var existing = database.FileObjects.Local.FindEntry(fileId);
        if (existing is not null)
        {
            await existing.ReloadAsync(ct);
            // Reload leaves an unsaved Added entity in that state if there is no row to complete.
            if (existing.State != EntityState.Unchanged) return;
        }

        var file = existing is null
            ? await database.FileObjects.SingleOrDefaultAsync(x => x.FileId == fileId, ct)
            : existing.Entity;
        if (file?.State != FileObjectState.Deleting) return;
        file.MarkDeleted(at);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (existing is null) database.Entry(file).State = EntityState.Detached;
    }
}
