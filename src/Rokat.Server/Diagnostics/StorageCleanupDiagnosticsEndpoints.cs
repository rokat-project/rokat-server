using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Configuration;
using Rokat.Server.Security;

namespace Rokat.Server.Diagnostics;

/// <summary>Projects storage capacity, remaining lifecycle records and the latest cleanup outcomes for administrators.</summary>
public static class StorageCleanupDiagnosticsEndpoints
{
    public static void MapStorageCleanupDiagnosticsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/admin/data-storage/diagnostics", ReadAsync)
            .WithMetadata(new AdministrationEndpointAccess("diagnostics"));
    }

    private static async Task<IResult> ReadAsync(HttpContext context, AdministrationService administration,
        RokatDbContext database, RokatOptions options, StorageCleanupDiagnostics diagnostics,
        CancellationToken cancellationToken)
    {
        await administration.AuthenticateSectionAsync(AccessCredentials.BearerToken(context.Request) ?? "",
            "diagnostics", cancellationToken: cancellationToken);
        context.Response.Headers.CacheControl = "no-store";
        var volume = StorageVolumeInfo.Read(options.Files.RootDirectory);
        var minimum = await database.ServerSettings.Select(x => x.MinimumFreeDiskPercent)
            .SingleAsync(cancellationToken);
        var objects = await database.FileObjects.Where(x => x.State != FileObjectState.Deleted)
            .SumAsync(x => (long?)x.Size, cancellationToken) ?? 0;
        var deleting = await database.FileObjects.CountAsync(x => x.State == FileObjectState.Deleting,
            cancellationToken);
        var terminalUploads = await database.FileUploads.CountAsync(x =>
            x.State == FileUploadState.Completed || x.State == FileUploadState.Cancelled ||
            x.State == FileUploadState.Expired, cancellationToken);
        var tombstones = await database.Messages.CountAsync(x => x.IsDeleted, cancellationToken);
        var undelivered = await database.OutboxEntries.CountAsync(cancellationToken);
        var orphanFiles = await database.OrphanFileObjects.CountAsync(cancellationToken);
        var orphanBytes = await database.OrphanFileObjects.SumAsync(x => (long?)x.Size, cancellationToken) ?? 0;
        var pendingModeration = await database.AutoModDeliveries.CountAsync(x => x.CompletedAt == null,
            cancellationToken);
        return Results.Ok(new
        {
            VolumeTotalBytes = volume?.TotalBytes,
            VolumeAvailableBytes = volume?.AvailableBytes,
            FileObjectBytes = objects,
            OrphanOriginalBytes = orphanBytes,
            MinimumFreeDiskPercent = minimum,
            UploadsBlocked = volume is not null && (decimal)volume.AvailableBytes * 100 <
                (decimal)volume.TotalBytes * minimum,
            Queue = new
            {
                DeletingFiles = deleting,
                TerminalUploads = terminalUploads,
                DeletedMessages = tombstones,
                UndeliveredEvents = undelivered,
                OrphanOriginals = orphanFiles,
                PendingModerationDeliveries = pendingModeration
            },
            Cleanup = diagnostics.Read()
        });
    }
}
