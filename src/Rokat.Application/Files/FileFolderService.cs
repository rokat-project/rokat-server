using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;

namespace Rokat.Application.Files;

/// <summary>Persists catalog folder mutations within one database consistency boundary.</summary>
public interface IFileFolderStore
{
    Task<FileFolder> CreateAsync(Guid actorId, string name, Guid? parentId, DateTimeOffset at, CancellationToken ct);

    Task<FileFolder> ChangeAsync(Guid actorId, Guid folderId, string name, Guid? parentId, long expectedVersion,
        DateTimeOffset at, CancellationToken ct);

    Task RemoveAsync(Guid actorId, Guid folderId, long expectedVersion, CancellationToken ct);
}

/// <summary>Authorizes catalog folder commands and serializes them with file publication and cleanup.</summary>
public sealed class FileFolderService(
    ChannelAuthorizationService authorization,
    IFileFolderStore store,
    TimeProvider clock)
{
    public async Task<FileFolder> CreateAsync(Guid actorId, string name, Guid? parentId,
        CancellationToken ct = default)
    {
        await RequireManagementAsync(actorId, ct);
        using var lease = await FileReferenceGate.EnterAsync(ct);
        return await store.CreateAsync(actorId, name, parentId, clock.GetUtcNow(), ct);
    }

    public async Task<FileFolder> ChangeAsync(Guid actorId, Guid folderId, string name, Guid? parentId,
        long expectedVersion, CancellationToken ct = default)
    {
        await RequireManagementAsync(actorId, ct);
        using var lease = await FileReferenceGate.EnterAsync(ct);
        return await store.ChangeAsync(actorId, folderId, name, parentId, expectedVersion, clock.GetUtcNow(), ct);
    }

    public async Task RemoveAsync(Guid actorId, Guid folderId, long expectedVersion, CancellationToken ct = default)
    {
        await RequireManagementAsync(actorId, ct);
        using var lease = await FileReferenceGate.EnterAsync(ct);
        await store.RemoveAsync(actorId, folderId, expectedVersion, ct);
    }

    private Task RequireManagementAsync(Guid actorId, CancellationToken ct)
    {
        return authorization.RequireServerAsync(actorId,
            ChannelPermissionRequirements.FileStorageManagement, ct);
    }
}
