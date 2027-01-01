using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;

namespace Rokat.Application.Files;

public sealed record CatalogPublication(CatalogFile Catalog, FileObject File);

public sealed record FileCleanupCandidate(string StorageKey, string? PreviewStorageKey);

/// <summary>Persists catalog publication commands together with their source and content-ownership checks.</summary>
public interface IFileCatalogStore
{
    Task<CatalogPublication> PublishAsync(Guid actorId, PublishCatalogFileRequest request, DateTimeOffset at,
        CancellationToken ct);

    Task<CatalogPublication> ChangeAsync(Guid actorId, Guid catalogFileId, UpdateCatalogFileRequest request,
        CancellationToken ct);

    Task<Guid> RemoveAsync(Guid actorId, Guid catalogFileId, CancellationToken ct);
}

/// <summary>Persists physical cleanup intent only after the last catalog and message references disappear.</summary>
public interface IUnreferencedFileStore
{
    Task<FileCleanupCandidate?> BeginDeletionAsync(Guid fileId, DateTimeOffset at, CancellationToken ct);
    Task CompleteDeletionAsync(Guid fileId, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Authorizes catalog commands and releases reference leases before durable physical cleanup.</summary>
public sealed class FileCatalogService(
    ChannelAuthorizationService authorization,
    IFileCatalogStore catalog,
    IUnreferencedFileStore unreferenced,
    IFileBlobStore blobs,
    IFilePreviewStore previews,
    TimeProvider clock)
{
    private readonly UnreferencedFileDeletion _deletion = new(unreferenced, blobs, previews);

    public async Task<CatalogPublication> PublishAsync(Guid actorId, PublishCatalogFileRequest request,
        CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty) throw new ArgumentException("A request identity is required.");
        using var lease = await FileReferenceGate.EnterAsync(ct);
        await authorization.RequireServerAsync(actorId, ChannelPermission.UseFileStorage, ct);
        return await catalog.PublishAsync(actorId, request, clock.GetUtcNow(), ct);
    }

    public async Task<CatalogPublication> ChangeAsync(Guid actorId, Guid catalogFileId,
        UpdateCatalogFileRequest request, CancellationToken ct = default)
    {
        await RequireManagementAsync(actorId, ct);
        using var lease = await FileReferenceGate.EnterAsync(ct);
        return await catalog.ChangeAsync(actorId, catalogFileId, request, ct);
    }

    public async Task RemoveAsync(Guid actorId, Guid catalogFileId, CancellationToken ct = default)
    {
        Guid fileId;
        using (await FileReferenceGate.EnterAsync(ct))
        {
            await RequireManagementAsync(actorId, ct);
            fileId = await catalog.RemoveAsync(actorId, catalogFileId, ct);
        }

        await DeleteUnreferencedAsync(fileId, ct);
    }

    /// <summary>Cleans bytes after reference removal and leaves busy files for the cleanup worker to retry.</summary>
    public Task DeleteUnreferencedAsync(Guid fileId, CancellationToken ct = default)
    {
        return _deletion.DeleteAsync(fileId, clock.GetUtcNow, ct, deferOnStorageFailure: true);
    }

    private Task RequireManagementAsync(Guid actorId, CancellationToken ct)
    {
        return authorization.RequireServerAsync(actorId,
            ChannelPermissionRequirements.FileStorageManagement, ct);
    }
}
