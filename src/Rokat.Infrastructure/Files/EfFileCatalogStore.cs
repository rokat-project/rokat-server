using System.Data;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Loads publication facts and commits domain catalog mutations without involving HTTP or physical storage.</summary>
public sealed class EfFileCatalogStore(RokatDbContext database, ChannelAuthorizationService authorization)
    : IFileCatalogStore
{
    public async Task<CatalogPublication> PublishAsync(Guid actorId, PublishCatalogFileRequest request,
        DateTimeOffset at, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        try
        {
            await Security.SessionMutationAccess.LockUsersAsync(database, [actorId], ct);
            await Moderation.MemberTimeoutAccess.RequireAsync(database, actorId,
                TimeProvider.System, ct);
            await authorization.RequireServerAsync(actorId, ChannelPermission.UseFileStorage, ct);
            var upload = await database.FileUploads.SingleOrDefaultAsync(x => x.UploadId == request.UploadId, ct) ??
                         throw new TextChannelException(ApiErrorCodes.FileNotFound, "The upload was not found.");
            var fileId = upload.RequireCatalogSource(actorId);
            if (upload.Purpose == FileUploadPurpose.MessageAttachment)
            {
                if (upload.ChannelId is not { } sourceChannel)
                    throw new TextChannelException(ApiErrorCodes.FileSourceUnavailable,
                        "The source channel is unavailable.");
                await authorization.RequireAsync(actorId, sourceChannel, ChannelPermission.ViewChannel, ct);
            }

            var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
                ? upload.OriginalFileName
                : request.DisplayName.Trim();
            var receipt = await database.CatalogPublicationReceipts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
            receipt?.RequireSameRequest(request.UploadId, actorId, request.FolderId, displayName);
            var file = await database.FileObjects.AsNoTracking().SingleAsync(x => x.FileId == fileId, ct);
            file.RequireReady();
            if (receipt is not null)
            {
                var previous =
                    await database.CatalogFiles.SingleOrDefaultAsync(x => x.CatalogFileId == request.RequestId, ct)
                    ?? throw new TextChannelException(ApiErrorCodes.FileSourceUnavailable,
                        "The catalog publication has been removed.");
                await transaction.CommitAsync(ct);
                return new CatalogPublication(previous, file);
            }

            await RequireFolderAsync(request.FolderId, ct);
            var publication = new CatalogFile(request.RequestId, fileId, actorId, request.FolderId, displayName, at);
            database.CatalogFiles.Add(publication);
            database.CatalogPublicationReceipts.Add(new CatalogPublicationReceipt(request.RequestId, request.UploadId,
                fileId, actorId,
                request.FolderId, displayName, at));
            await database.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new CatalogPublication(publication, file);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<CatalogPublication> ChangeAsync(Guid actorId, Guid catalogFileId,
        UpdateCatalogFileRequest request, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        try
        {
            var publication = await LoadManagedPublicationAsync(actorId, catalogFileId, ct);
            publication.RequireVersion(request.ExpectedVersion);
            await RequireFolderAsync(request.FolderId, ct);
            publication.Change(
                string.IsNullOrWhiteSpace(request.DisplayName) ? publication.DisplayName : request.DisplayName,
                request.FolderId);
            var file = await database.FileObjects.AsNoTracking().SingleAsync(x => x.FileId == publication.FileId, ct);
            await database.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new CatalogPublication(publication, file);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<Guid> RemoveAsync(Guid actorId, Guid catalogFileId, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        try
        {
            var publication = await LoadManagedPublicationAsync(actorId, catalogFileId, ct);
            database.CatalogFiles.Remove(publication);
            await database.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return publication.FileId;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<CatalogFile> LoadManagedPublicationAsync(Guid actorId, Guid catalogFileId, CancellationToken ct)
    {
        await authorization.RequireServerAsync(actorId,
            ChannelPermissionRequirements.FileStorageManagement, ct);
        var publication = await database.CatalogFiles.SingleOrDefaultAsync(x => x.CatalogFileId == catalogFileId, ct) ??
                          throw new TextChannelException(ApiErrorCodes.FileNotFound, "The catalog publication was not found.");
        await new AdministrationProtection(database).RequireAsync(actorId, publication.PublishedByUserId, true, ct);
        return publication;
    }

    private async Task RequireFolderAsync(Guid? folderId, CancellationToken ct)
    {
        if (folderId is { } id && !await database.FileFolders.AnyAsync(x => x.FolderId == id, ct))
            throw new TextChannelException(ApiErrorCodes.FileNotFound, "The target folder was not found.");
    }
}
