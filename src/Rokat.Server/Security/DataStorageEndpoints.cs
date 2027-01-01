using System.Diagnostics;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;
using Rokat.Server.Files;

namespace Rokat.Server.Security;

/// <summary>Exposes one authorized storage policy and an independent manual SQLite maintenance action.</summary>
public static class DataStorageEndpoints
{
    public static void MapDataStorageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.AdminDataStorageSettingsPath, ReadAsync)
            .WithMetadata(new AdministrationEndpointAccess("dataRetention"));
        endpoints.MapPut(ProtocolConstants.AdminDataStorageSettingsPath, UpdateAsync)
            .WithMetadata(new AdministrationEndpointAccess("dataRetention"));
        endpoints.MapPost(ProtocolConstants.AdminDataStorageCompactPath, CompactAsync)
            .WithMetadata(new AdministrationEndpointAccess("dataRetention"));
    }

    private static async Task<IResult> ReadAsync(HttpContext context, AdministrationService administration,
        ISecurityStore store, SqliteCompactionService compaction, DiskSpaceAdmission disk,
        CancellationToken cancellationToken)
    {
        await AdministrationRequestAuthorization.RequireCurrentAsync(context, administration, Token(context),
            cancellationToken);
        var settings = RequireSettings(context, await store.GetServerSettingsAsync(cancellationToken));
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(ToDto(settings, compaction.IsSupported,
            (await disk.ReadAsync(cancellationToken)).UploadsBlocked,
            (await store.GetNetworkSettingsAsync(cancellationToken)).RetentionDays));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, UpdateDataStorageSettingsRequest request,
        AdministrationService administration, ISecurityStore store, SqliteCompactionService compaction,
        DiskSpaceAdmission disk, Network.NetworkChangePublisher changes, CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        await administration.SetDataStorageSettingsAsync(request.MessageRetentionDays, request.UserRetentionDays,
            request.AvatarRetentionDays, request.LogRetentionDays, request.ServiceRetentionDays,
            request.MinimumFreeDiskPercent, request.DeviceHistoryRetentionDays, Token(context), cancellationToken,
            request.NetworkRetentionDays);
        if (request.NetworkRetentionDays.HasValue)
            await changes.NotifyAsync(cancellationToken, publicationChanged: false);
        var settings = RequireSettings(context, await store.GetServerSettingsAsync(cancellationToken));
        return Results.Ok(ToDto(settings, compaction.IsSupported,
            (await disk.ReadAsync(cancellationToken)).UploadsBlocked,
            (await store.GetNetworkSettingsAsync(cancellationToken)).RetentionDays));
    }

    private static async Task<IResult> CompactAsync(HttpContext context, CompactSqliteRequest request,
        AdministrationService administration, SqliteCompactionService compaction, StorageCleanupDiagnostics diagnostics,
        CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        await administration.AuthenticateSectionAsync(Token(context), "dataRetention", cancellationToken: cancellationToken);
        if (!compaction.IsSupported)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "SQLite compaction is unavailable for this database provider.");
        diagnostics.Started("sqlite-compaction");
        var started = Stopwatch.GetTimestamp();
        try
        {
            await compaction.CompactAsync(cancellationToken);
            diagnostics.Succeeded("sqlite-compaction", 0);
        }
        catch (Exception exception)
        {
            var maintenance = exception as DatabaseMaintenanceException;
            var code = maintenance?.Code ?? "CompactionFailed";
            diagnostics.Failed("sqlite-compaction", code);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;

            var (phase, providerCode) = SqliteCompactionService.ReadFailureDetails(exception);
            SafeExceptionLogging.Write(context, exception, operation: "SqliteCompaction", failureCode: code,
                levelOverride: maintenance is null ? LogLevel.Error : LogLevel.Warning,
                phase: phase, providerCode: providerCode,
                operationElapsedMs: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }

        return Results.NoContent();
    }

    private static DataStorageSettingsDto ToDto(ServerSettings settings, bool sqlite, bool diskSpaceLow, int networkDays)
    {
        return new DataStorageSettingsDto(settings.MessageRetentionDays ?? 0, settings.UserRetentionDays ?? 0,
            settings.AvatarRetentionDays,
            settings.LogRetentionDays, settings.ServiceRetentionDays, settings.MinimumFreeDiskPercent,
            settings.DeviceHistoryRetentionDays, sqlite,
            diskSpaceLow, networkDays);
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request)
               ?? throw new SessionRevokedException();
    }

    private static ServerSettings RequireSettings(HttpContext context, ServerSettings? settings)
    {
        if (settings is not null) return settings;
        var exception = new InvalidOperationException("Server settings are not initialized.");
        SafeExceptionLogging.Write(context, exception, operation: "AdminDataStorage",
            failureCode: "ServerSettingsMissing", levelOverride: LogLevel.Error);
        throw exception;
    }
}
