using Rokat.Application.Media;
using Rokat.Application.Security;
using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Server.Security;

/// <summary>Lists and independently revokes the devices registered to an authenticated profile.</summary>
public static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/devices", ListAsync);
        endpoints.MapPatch("/api/v1/devices/{deviceId:guid}", RenameAsync);
        endpoints.MapDelete("/api/v1/devices/others", RevokeOthersAsync);
        endpoints.MapDelete("/api/v1/devices/{deviceId:guid}", RevokeAsync);
    }

    private static async Task<IResult> ListAsync(HttpContext context, RokatDbContext database,
        IRealtimeConnectionRegistry realtime, TimeProvider clock, CancellationToken cancellationToken)
    {
        var actor = RequireDevice(context);
        context.Response.Headers.CacheControl = "no-store";
        var devices = await database.NotificationDevices().Where(device => device.UserId == actor.UserId)
            .OrderBy(device => device.CreatedAt).ToArrayAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var activeSessions = await database.AuthSessions.AsNoTracking().Where(session =>
                session.UserId == actor.UserId && session.RevokedAt == null &&
                session.AccessExpiresAt > now &&
                session.DeviceId != null)
            .Select(session => new { session.DeviceId, session.Id }).ToArrayAsync(cancellationToken);
        var onlineDevices = activeSessions.Where(session => realtime.IsSessionConnected(session.Id))
            .Select(session => session.DeviceId!.Value).ToHashSet();
        var enabled = devices.Where(device =>
                device.NotificationMode != Domain.Security.DeviceNotificationMode.Disabled)
            .Select(device => device.Id).ToHashSet();
        var eligible = activeSessions.Where(session => enabled.Contains(session.DeviceId!.Value))
            .Select(session => session.Id).ToHashSet();
        var selected = realtime.ActiveNotificationDevice(actor.UserId, eligible, now);
        var route = devices.FirstOrDefault()?.ProfileRoute;
        return Results.Ok(new DeviceListResponse((DeviceDto[])[.. devices.Select(device => new DeviceDto(device.Id, device.Name,
            device.CreatedAt, device.LastSeenAt, device.Id == actor.DeviceId, onlineDevices.Contains(device.Id))
        {
            NotificationMode = (DeviceNotificationMode)(int)device.NotificationMode
        })], selected)
        {
            ProfileNotificationMode = (DeviceNotificationMode)(int)
                (route?.Mode ?? Domain.Security.DeviceNotificationMode.ActiveDeviceOnly),
            SelectedNotificationDeviceId = route?.SelectedDeviceId
        });
    }

    private static async Task<IResult> RenameAsync(HttpContext context, Guid deviceId, RenameDeviceRequest request,
        UserDeviceStore devices, IRealtimeConnectionRegistry realtime, CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 80)
            throw new ArgumentException("The device name is invalid.", nameof(request));
        var actor = RequireDevice(context);
        await devices.RenameAsync(actor, deviceId, request.Name, cancellationToken);
        await realtime.NotifyDeviceListChangedAsync(actor.UserId);
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeAsync(HttpContext context, Guid deviceId, UserDeviceStore devices,
        IRealtimeConnectionRegistry realtime, IMediaSessionStore media,
        CancellationToken cancellationToken)
    {
        var actor = RequireDevice(context);
        var sessions = await devices.RevokeAsync(actor, [deviceId], cancellationToken);
        await DisconnectAsync(sessions, realtime, media);
        await realtime.NotifyDeviceListChangedAsync(actor.UserId);
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeOthersAsync(HttpContext context, UserDeviceStore devices,
        IRealtimeConnectionRegistry realtime, IMediaSessionStore media,
        CancellationToken cancellationToken)
    {
        var actor = RequireDevice(context);
        var sessions = await devices.RevokeOthersAsync(actor, cancellationToken);
        await DisconnectAsync(sessions, realtime, media);
        await realtime.NotifyDeviceListChangedAsync(actor.UserId);
        return Results.NoContent();
    }

    private static async Task DisconnectAsync(Guid[] sessions,
        IRealtimeConnectionRegistry realtime, IMediaSessionStore media)
    {
        if (sessions.Length == 0) return;
        using var timeout = new CancellationTokenSource();
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var disconnects = sessions.Select(session => realtime.DisconnectSessionAsync(session,
            "DeviceDisconnected", timeout.Token)).Append(media.RevokeForKickAsync(sessions, timeout.Token));
        await Task.WhenAll(disconnects);
    }

    private static SessionPrincipal RequireDevice(HttpContext context)
    {
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        return principal.IsBot || principal.DeviceId is null
            ? throw new ConnectionSecurityException("A registered device session is required.", ApiErrorCodes.Forbidden)
            : principal;
    }
}
