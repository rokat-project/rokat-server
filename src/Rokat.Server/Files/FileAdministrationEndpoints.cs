using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Rokat.Server.Configuration;
using Rokat.Server.Security;
using static Rokat.Server.Files.FileEndpointSupport;

namespace Rokat.Server.Files;

/// <summary>Reports storage usage and applies administrator upload and storage settings.</summary>
internal static class FileAdministrationEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.AdminFileSettingsPath, GetSettingsAsync)
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
        endpoints.MapGet("/api/v1/admin/files/storage", GetAdminStorageAsync)
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
        endpoints.MapDelete("/api/v1/admin/files/storage/{category}", ClearStorageAsync)
            .AddEndpointFilter<FileApiExceptionFilter>()
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
        endpoints.MapPut(ProtocolConstants.AdminFileSettingsPath, UpdateSettingsAsync)
            .AddEndpointFilter<FileApiExceptionFilter>()
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
        endpoints.MapGet(ProtocolConstants.AdminFileCatalogPath, GetAdminCatalogAsync)
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
        endpoints.MapGet(ProtocolConstants.AdminFileUploadsPath, GetAdminUploadsAsync)
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
        endpoints.MapDelete(ProtocolConstants.AdminFileUploadsPath + "/{uploadId:guid}", CancelAdminUploadAsync)
            .AddEndpointFilter<FileApiExceptionFilter>()
            .WithMetadata(new AdministrationEndpointAccess("fileLimits"));
    }

    private static async Task<IResult> ClearStorageAsync(HttpContext context, string category,
        StorageCleanupService cleanup, CancellationToken cancellationToken)
    {
        if (!AdminStorageQuery.Categories.Contains(category, StringComparer.Ordinal))
            throw FileError(ApiErrorCodes.InvalidRequest, "Unknown storage category.");
        var actor = context.Items[typeof(Rokat.Application.Security.AdministrationPrincipal)] as
                        Rokat.Application.Security.AdministrationPrincipal ??
                    throw new Rokat.Application.Security.SessionRevokedException();
        await cleanup.ClearAsync(actor, category, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetAdminCatalogAsync(RokatDbContext database,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await database.CatalogFiles.AsNoTracking().Join(database.FileObjects.AsNoTracking(),
                x => x.FileId,
                x => x.FileId,
                (x, f) => new { x, f }).OrderByDescending(x => x.f.Size).ThenByDescending(x => x.x.PublishedAt)
            .ThenBy(x => x.x.CatalogFileId).Take(10)
            .Select(x => ToDto(x.x, x.f)).ToListAsync(cancellationToken));
    }

    private static async Task<IResult> GetAdminUploadsAsync(RokatDbContext database,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await database.FileUploads.AsNoTracking()
            .Where(upload => upload.State == FileUploadState.Active || upload.State == FileUploadState.Completing)
            .OrderByDescending(x => x.LastActivityAt).Take(500)
            .Select(x => new FileUploadStatusDto(x.UploadId, x.ExpectedLength, null, x.State.ToString(),
                x.LastActivityAt, x.ExpiresAt, x.FileId)).ToListAsync(cancellationToken));
    }

    private static async Task<IResult> CancelAdminUploadAsync(HttpContext context, Guid uploadId,
        FileUploadService uploads, CancellationToken cancellationToken)
    {
        var actor = context.Items[typeof(Rokat.Application.Security.AdministrationPrincipal)] as
                        Rokat.Application.Security.AdministrationPrincipal ??
                    throw new Rokat.Application.Security.SessionRevokedException();
        await uploads.CancelAsAdministratorAsync(new Rokat.Application.Security.SessionPrincipal(
            actor.UserId, actor.SessionId, 0), uploadId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetSettingsAsync(RokatDbContext database,
        IFileBlobStore blobs, IFilePreviewStore previews, RokatOptions options, CancellationToken cancellationToken)
    {
        var settings = await database.FileStorageSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        var disk = StorageVolumeInfo.Read(options.Files.RootDirectory);
        return Results.Ok(new FileStorageUsageDto(settings?.MaximumFileSizeBytes ?? blobs.MaximumFileSizeBytes,
            settings?.QuotaBytes ?? blobs.QuotaBytes, blobs.UsedBytes, blobs.ReservedBytes,
            Math.Max(0, blobs.QuotaBytes - blobs.UsedBytes - blobs.ReservedBytes), previews.UsedBytes,
            disk?.TotalBytes, disk?.AvailableBytes, settings?.Version ?? 1));
    }

    private static async Task<IResult> UpdateSettingsAsync(HttpContext context,
        UpdateFileStorageSettingsRequest request, RokatDbContext database, IFileBlobStore blobs,
        IFilePreviewStore previews, RokatOptions options,
        CancellationToken cancellationToken)
    {
        if (request.RequestId == Guid.Empty || request.MaximumFileSizeBytes <= 0 ||
            request.QuotaBytes < request.MaximumFileSizeBytes)
            throw FileError(ApiErrorCodes.InvalidRequest, "The file settings are invalid.");
        using var lease = await FileReferenceGate.EnterAsync(cancellationToken);
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var actor = context.Items[typeof(Rokat.Application.Security.AdministrationPrincipal)] as
                        Rokat.Application.Security.AdministrationPrincipal ??
                    throw new Rokat.Application.Security.SessionRevokedException();
        var actorId = await AdministrationStoreAccess.RequireAsync(database,
            actor.SessionId, Domain.Channels.ChannelPermission.ManageStorageLimits, TimeProvider.System,
            cancellationToken);
        if (actorId != actor.UserId) throw new Rokat.Application.Security.SessionRevokedException();
        var settings = await database.FileStorageSettings.SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        var exists = settings is not null;
        settings ??= new FileStorageSettings();
        if (exists && settings.Version != request.ExpectedVersion)
            throw FileError(ApiErrorCodes.Conflict, "The file settings changed concurrently.");
        settings.SetLimits(request.MaximumFileSizeBytes, request.QuotaBytes);
        if (exists) database.FileStorageSettings.Update(settings);
        else database.FileStorageSettings.Add(settings);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // A rejected or failed database write must never change the policy enforced by the blob store.
        blobs.UpdateLimits(request.MaximumFileSizeBytes, request.QuotaBytes);
        return await GetSettingsAsync(database, blobs, previews, options, cancellationToken);
    }

    private static async Task<IResult> GetAdminStorageAsync(string? category, int? page, RokatDbContext database,
        ProfileMediaSizeIndex sizes, CancellationToken cancellationToken)
    {
        category ??= "catalog";
        if (!AdminStorageQuery.Categories.Contains(category, StringComparer.Ordinal)) return Results.BadRequest();
        await sizes.RefreshPendingAsync(cancellationToken);
        var query = new AdminStorageQuery(database);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var snapshot = await query.ReadAsync(category, page ?? 0, cancellationToken);
            // Revalidate only the selected profile assets. The transaction has ended, so
            // a changed size is visible to the next aggregate/page snapshot.
            if (snapshot.ProfileKeys.Count == 0 ||
                !await sizes.RefreshKeysAsync(snapshot.ProfileKeys, cancellationToken))
                return Results.Ok(snapshot.Page);
        }

        // If assets keep changing, return one final consistent database snapshot after
        // the last bounded physical-size refresh rather than looping indefinitely.
        return Results.Ok((await query.ReadAsync(category, page ?? 0, cancellationToken)).Page);
    }
}
