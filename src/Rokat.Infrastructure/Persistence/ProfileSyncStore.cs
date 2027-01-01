using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Security;
using ContractsNotificationMode = Rokat.Contracts.Realtime.DeviceNotificationMode;
using DomainNotificationMode = Rokat.Domain.Security.DeviceNotificationMode;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Serializes shared read positions and settings with profile access and device revocation.</summary>
public sealed class ProfileSyncStore(RokatDbContext database, TimeProvider? clock = null)
{
    public async Task<ContractsNotificationMode> GetDeviceNotificationModeAsync(Guid userId, Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        var stored = await database.NotificationDevices().Where(item => item.Id == deviceId &&
                item.UserId == userId)
            .Select(item => (DomainNotificationMode?)item.NotificationMode).SingleOrDefaultAsync(cancellationToken)
            ?? throw new SessionRevokedException();
        return (ContractsNotificationMode)stored;
    }

    public Task<ContractsNotificationMode> SetDeviceNotificationModeAsync(SessionPrincipal actor,
        ContractsNotificationMode mode, CancellationToken token = default, Guid? targetDeviceId = null) =>
        WriteAsync(actor, async () =>
        {
            if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            if (targetDeviceId.HasValue && mode != ContractsNotificationMode.ThisDeviceOnly)
                throw new ArgumentException("Only a single-device destination accepts a target.", nameof(targetDeviceId));
            var devices = database.UserDevices.Where(item => item.UserId == actor.UserId && item.RevokedAt == null);
            if (mode == ContractsNotificationMode.Disabled)
            {
                var current = await devices.SingleAsync(item => item.Id == actor.DeviceId, token);
                current.SetNotificationsDisabled(true);
                return mode;
            }

            var destination = mode == ContractsNotificationMode.ThisDeviceOnly ? targetDeviceId ?? actor.DeviceId : null;
            if (destination.HasValue && !await devices.AnyAsync(item => item.Id == destination, token))
                throw new ArgumentException("Unknown notification destination.", nameof(targetDeviceId));
            var routes = database.Set<ProfileNotificationRoute>();
            var route = await routes.SingleOrDefaultAsync(item => item.UserId == actor.UserId, token);
            if (route is null)
            {
                route = new ProfileNotificationRoute(actor.UserId);
                routes.Add(route);
            }
            route.Select((DomainNotificationMode)mode, destination);
            // An explicit routing choice re-enables its destinations.
            foreach (var device in await devices.Where(item => item.NotificationMode == DomainNotificationMode.Disabled &&
                         (!destination.HasValue || item.Id == destination)).ToArrayAsync(token))
                device.SetNotificationsDisabled(false);
            return destination.HasValue && destination != actor.DeviceId ? ContractsNotificationMode.Disabled : mode;
        }, token);

    public async Task<IReadOnlyList<ProfileReadPositionDto>> GetReadPositionsAsync(Guid userId,
        CancellationToken cancellationToken = default) =>
        await database.Set<ProfileReadPosition>().AsNoTracking()
            .Where(item => item.UserId == userId)
            .OrderBy(item => item.ScopeId)
            .Select(item => new ProfileReadPositionDto(item.ScopeId, item.Sequence))
            .ToArrayAsync(cancellationToken);

    public Task<ProfileReadPositionDto> AdvanceReadPositionAsync(SessionPrincipal actor, Guid scopeId, long sequence,
        CancellationToken token = default) =>
        WriteAsync(actor, async () =>
        {
            if (scopeId == Guid.Empty || sequence < 0 ||
                await ReadScopeSequenceAsync(scopeId, token) is not { } latest || sequence > latest)
                throw new ArgumentOutOfRangeException(nameof(sequence));
            var rows = database.Set<ProfileReadPosition>();
            var current = await rows.SingleOrDefaultAsync(
                row => row.UserId == actor.UserId && row.ScopeId == scopeId, token);
            if (current is null)
            {
                current = new ProfileReadPosition(actor.UserId, scopeId, sequence);
                rows.Add(current);
            }
            else current.Advance(sequence);
            return new ProfileReadPositionDto(scopeId, current.Sequence);
        }, token);

    public async Task<IReadOnlyList<ProfileChannelPreferenceDto>> GetChannelPreferencesAsync(Guid userId,
        CancellationToken cancellationToken = default) =>
        await database.Set<ProfileChannelPreference>().AsNoTracking()
            .Where(item => item.UserId == userId)
            .OrderBy(item => item.ScopeId)
            .Select(item => new ProfileChannelPreferenceDto(item.ScopeId, item.IsMuted))
            .ToArrayAsync(cancellationToken);

    public Task<ProfileChannelPreferenceDto> SetChannelMutedAsync(SessionPrincipal actor, Guid scopeId, bool isMuted,
        CancellationToken token = default) =>
        WriteAsync(actor, async () =>
        {
            if (scopeId == Guid.Empty) throw new ArgumentException("A scope is required.", nameof(scopeId));
            if (await ReadScopeSequenceAsync(scopeId, token) is null)
                throw new ArgumentOutOfRangeException(nameof(scopeId));
            var preferences = database.Set<ProfileChannelPreference>();
            var current = await preferences.SingleOrDefaultAsync(
                row => row.UserId == actor.UserId && row.ScopeId == scopeId, token);
            if (current is null) preferences.Add(new ProfileChannelPreference(actor.UserId, scopeId, isMuted));
            else current.SetMuted(isMuted);
            return new ProfileChannelPreferenceDto(scopeId, isMuted);
        }, token);

    private async Task<long?> ReadScopeSequenceAsync(Guid scopeId, CancellationToken token)
    {
        // The channel may disappear after the endpoint's access check. Keep it alive until this write commits.
        if (database.Database.IsSqlite())
            return await database.Channels.Where(channel => channel.Id == scopeId)
                .Select(channel => (long?)channel.MessageSequence).SingleOrDefaultAsync(token);

        var rows = await database.Database.SqlQuery<long>(
            $"SELECT `MessageSequence` FROM `Channels` WHERE `Id` = {scopeId} LOCK IN SHARE MODE").ToArrayAsync(token);
        return rows.Length == 0 ? null : rows[0];
    }

    private async Task<T> WriteAsync<T>(SessionPrincipal actor, Func<Task<T>> update, CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        var session = await SessionMutationAccess.RequireAsync(database, actor, clock ?? TimeProvider.System, token);
        if (actor.DeviceId is not { } deviceId || session.DeviceId != deviceId ||
            !await database.UserDevices.AnyAsync(item => item.Id == deviceId && item.UserId == actor.UserId &&
                                                          item.RevokedAt == null, token))
            throw new SessionRevokedException();
        var result = await update().ConfigureAwait(false);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return result;
    }
}
