using System.Data;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Loads folder hierarchy facts and commits domain mutations under a serializable database transaction.</summary>
public sealed class EfFileFolderStore(RokatDbContext database, ChannelAuthorizationService authorization)
    : IFileFolderStore
{
    public async Task<FileFolder> CreateAsync(Guid actorId, string name, Guid? parentId, DateTimeOffset at,
        CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        await RequireManagementAsync(actorId, ct);
        var folder = new FileFolder(Guid.NewGuid(), actorId, name, parentId, at);
        if (parentId.HasValue) await RequirePlacementAsync(parentId, null, ct);
        await RequireUniqueNameAsync(parentId, folder.NormalizedName, null, ct);
        database.FileFolders.Add(folder);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return folder;
    }

    public async Task<FileFolder> ChangeAsync(Guid actorId, Guid folderId, string name, Guid? parentId,
        long expectedVersion, DateTimeOffset at, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        await RequireManagementAsync(actorId, ct);
        var folder = await ReadAsync(folderId, ct);
        await new AdministrationProtection(database).RequireAsync(actorId, folder.OwnerUserId, true, ct);
        folder.RequireVersion(expectedVersion);
        await RequirePlacementAsync(parentId, folderId, ct);
        var normalizedName = FileFolder.NormalizeName(name).NormalizedName;
        await RequireUniqueNameAsync(parentId, normalizedName, folderId, ct);
        folder.Change(name, parentId, at);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return folder;
    }

    public async Task RemoveAsync(Guid actorId, Guid folderId, long expectedVersion, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        await RequireManagementAsync(actorId, ct);
        var folder = await ReadAsync(folderId, ct);
        await new AdministrationProtection(database).RequireAsync(actorId, folder.OwnerUserId, true, ct);
        folder.RequireVersion(expectedVersion);
        FileFolder.RequireEmpty(await database.FileFolders.AnyAsync(x => x.ParentFolderId == folderId, ct),
            await database.CatalogFiles.AnyAsync(x => x.FolderId == folderId, ct));
        database.FileFolders.Remove(folder);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private Task RequireManagementAsync(Guid actorId, CancellationToken ct)
    {
        return authorization.RequireServerAsync(actorId,
            ChannelPermissionRequirements.FileStorageManagement, ct);
    }

    private async Task<FileFolder> ReadAsync(Guid folderId, CancellationToken ct)
    {
        return await database.FileFolders.SingleOrDefaultAsync(x => x.FolderId == folderId, ct) ??
               throw new TextChannelException(ApiErrorCodes.FileNotFound, "The folder was not found.");
    }

    private async Task RequirePlacementAsync(Guid? parentId, Guid? folderId, CancellationToken ct)
    {
        var parents = await database.FileFolders
            .Select(folder => new { folder.FolderId, folder.ParentFolderId })
            .ToDictionaryAsync(folder => folder.FolderId, folder => folder.ParentFolderId, ct);
        FileFolderPlacement.RequireValid(parents, parentId, folderId);
    }

    private async Task RequireUniqueNameAsync(Guid? parentId, string normalizedName, Guid? excludedId,
        CancellationToken ct)
    {
        if (await database.FileFolders.AnyAsync(x => x.ParentFolderId == parentId &&
                                                     x.NormalizedName == normalizedName &&
                                                     (!excludedId.HasValue || x.FolderId != excludedId.Value), ct))
            throw new FileRuleException(FileRuleFailure.Conflict,
                "A folder with this name already exists in the target folder.");
    }
}
