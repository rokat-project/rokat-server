using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Serializes device mutations with the authenticated profile session and direct-message queues.</summary>
public sealed class UserDeviceStore(RokatDbContext database, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task RenameAsync(SessionPrincipal actor, Guid deviceId, string name, CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, actor, _clock, token);
        var device = await database.UserDevices.SingleOrDefaultAsync(item => item.UserId == actor.UserId &&
            item.Id == deviceId && item.RevokedAt == null, token);
        if (device is null) throw new ConnectionSecurityException("Device not found.",
            ApiErrorCodes.Forbidden);
        device.Rename(name);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<Guid[]> RevokeAsync(SessionPrincipal actor, IReadOnlyCollection<Guid> requestedIds,
        CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, actor, _clock, token);
        var sessionIds = await RevokeLockedAsync(actor, requestedIds, _clock.GetUtcNow(), token);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return sessionIds;
    }

    public async Task<Guid[]> RevokeOthersAsync(SessionPrincipal actor, CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, actor, _clock, token);
        var ids = await database.UserDevices.Where(device => device.UserId == actor.UserId &&
                device.Id != actor.DeviceId)
            .Select(device => device.Id).Order().ToArrayAsync(token);
        var sessionIds = await RevokeLockedAsync(actor, ids, _clock.GetUtcNow(), token);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return sessionIds;
    }

    private async Task<Guid[]> RevokeLockedAsync(SessionPrincipal actor, IReadOnlyCollection<Guid> requestedIds,
        DateTimeOffset now, CancellationToken token)
    {
        var ids = requestedIds.Distinct().Order().ToArray();
        if (ids.Length == 0) return [];
        if (ids.Contains(actor.DeviceId ?? Guid.Empty))
            throw new ConnectionSecurityException("The current device cannot disconnect itself here.",
                ApiErrorCodes.Forbidden);

        var devices = await database.UserDevices.Where(device => device.UserId == actor.UserId &&
            ids.Contains(device.Id)).ToArrayAsync(token);
        if (devices.Length != ids.Length)
            throw new ConnectionSecurityException("Device not found.", ApiErrorCodes.Forbidden);
        var targetDeviceIds = devices.Select(device => device.Id).ToArray();
        var deviceSessions = await database.AuthSessions.Where(session => session.UserId == actor.UserId &&
                session.DeviceId != null && targetDeviceIds.Contains(session.DeviceId.Value))
            .OrderBy(session => session.Id).ToArrayAsync(token);
        await SessionMutationAccess.LockSessionRowsAsync(database,
            deviceSessions.Where(session => session.RevokedAt is null)
                .Select(session => (session.UserId, session.Id)), token);
        deviceSessions = await database.AuthSessions.Where(session => session.UserId == actor.UserId &&
                session.DeviceId != null && targetDeviceIds.Contains(session.DeviceId.Value))
            .OrderBy(session => session.Id).ToArrayAsync(token);

        var route = await database.Set<ProfileNotificationRoute>()
            .SingleOrDefaultAsync(item => item.UserId == actor.UserId, token);
        if (route?.SelectedDeviceId is { } selected && targetDeviceIds.Contains(selected))
            route.Select(Domain.Security.DeviceNotificationMode.ActiveDeviceOnly);

        foreach (var device in devices.Where(device => device.RevokedAt is null))
        {
            device.Revoke(now);
            await database.RevokeDirectMessageDeviceAsync(actor.UserId, device.Id, token, now);
        }
        foreach (var session in deviceSessions.Where(session => session.RevokedAt is null)) session.Revoke(now);
        // Return prior sessions too. The caller retries media cleanup after transient SFU failures.
        return [.. deviceSessions.Select(session => session.Id)];
    }
}
