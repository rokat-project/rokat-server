using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Media;

/// <summary>Uses the regular channel and chat storage for voice rooms whose lifetime belongs to their participants.</summary>
public sealed partial class RuntimeMediaSessionStore
{
    public async Task<(TextChannelRecord Channel, MediaSessionAccess Access)> CreateTemporaryAsync(
        SessionPrincipal principal, Guid requestId, string name, CancellationToken cancellationToken = default)
    {
        return await CreateTemporaryCoreAsync(principal, requestId, name, null, cancellationToken);
    }

    public Task<(TextChannelRecord Channel, MediaSessionAccess Access)> CreateTemporaryWithTransferAsync(
        SessionPrincipal principal, Guid requestId, string name, Guid expectedExistingSessionId,
        CancellationToken cancellationToken = default)
    {
        return expectedExistingSessionId == Guid.Empty
            ? throw new MediaAccessException("MediaSessionConflict")
            : CreateTemporaryCoreAsync(principal, requestId, name, expectedExistingSessionId, cancellationToken);
    }

    private async Task<(TextChannelRecord Channel, MediaSessionAccess Access)> CreateTemporaryCoreAsync(
        SessionPrincipal principal, Guid requestId, string name, Guid? expectedExistingSessionId,
        CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Trim().Length > 128)
            throw new TextChannelException("InvalidRequest", "A room name and request identity are required.");
        if (!state.Ready || temporaryRooms is null) throw new MediaAccessException("MediaUnavailable");
        var authorization = new SqliteChannelAuthorizationStore(database);
        await new ChannelAuthorizationService(authorization).RequireServerAsync(principal.UserId,
            ChannelPermission.CreateTemporaryRooms, cancellationToken);
        var created = false;
        var channelId = requestId;
        MediaSessionAccess access;
        try
        {
            await using (var transaction = await database.BeginChannelMutationAsync(cancellationToken))
            {
                await RequireAfkSessionAsync(principal, cancellationToken);
                await Moderation.MemberTimeoutAccess.RequireAsync(database, principal.UserId,
                    clock, cancellationToken);
                await new ChannelAuthorizationService(authorization).RequireServerAsync(principal.UserId,
                    ChannelPermission.CreateTemporaryRooms, cancellationToken);
                var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken);
                if (channel is not null)
                {
                    if (channel.TemporaryOwnerId != principal.UserId || channel.Name != name.Trim())
                        throw new TextChannelException("Conflict", "The room request has already been used.");
                }
                else
                {
                    channel = new Channel(channelId, ChannelType.Voice, name.Trim());
                    channel.MarkAsTemporary(principal.UserId);
                    database.Channels.Add(channel);
                    SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
                    await database.SaveChannelChangesAsync(cancellationToken);
                    created = true;
                }

                await transaction.CommitAsync(cancellationToken);
            }

            access = expectedExistingSessionId is { } expected
                ? await TransferAsync(principal, channelId, expected, cancellationToken)
                : await EnterAsync(principal, channelId, cancellationToken: cancellationToken);
        }
        catch when (created)
        {
            // Another request may have entered since the channel commit. Only reclaim an empty room.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var entry = state.TrackEntry(channelId, out var room);
            await DeleteTemporaryCoreAsync(room, revokeAdmissions: false, cleanup.Token);
            throw;
        }

        // The admission is active. A response failure cannot roll it back or restore a transferred session.
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var record = await new SqliteTextChannelStore(database, authorization)
                         .GetChannelAsync(principal.UserId, channelId, completion.Token)
                     ?? throw new MediaAccessException("ChannelNotFound");
        return (record, access);
    }

    public async Task DeleteTemporaryAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId,
            cancellationToken);
        if (channel is null) return;
        if (!channel.IsTemporary) throw new TextChannelException("Forbidden", "The channel is not temporary.");
        if (channel.TemporaryOwnerId != principal.UserId)
            await new ChannelAuthorizationService(new SqliteChannelAuthorizationStore(database))
                .RequireServerAsync(principal.UserId, ChannelPermission.ManageChannels, cancellationToken);
        if (temporaryRooms is null) throw new MediaAccessException("MediaUnavailable");
        // Register an intent even before the first entry creates a room. Deletion and
        // admission insertion must share the same room generation and gate.
        using var entry = state.TrackEntry(channelId, out var room);

        await DeleteTemporaryCoreAsync(room, revokeAdmissions: true, cancellationToken);
    }

    private async Task DeleteTemporaryCoreAsync(RuntimeRoom room, bool revokeAdmissions, CancellationToken cancellationToken)
    {
        if (!await room.TryWaitAsync(cancellationToken)) return;
        try
        {
            if (revokeAdmissions)
                foreach (var admission in room.ActiveAdmissions.Values)
                    state.Revoke(admission, clock.GetUtcNow(), "ChannelDeleted");
            // Creation can fail before Enter marks the room. Its rollback must still respect
            // a move accepted since the channel was committed. Only explicit deletion overrides it.
            room.IsTemporary = true;
            await DeleteEmptyTemporaryRoomAsync(room, force: revokeAdmissions);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    /// <summary>Runs under the room gate so a concurrent entry cannot reopen a channel after its final departure.</summary>
    private async Task DeleteEmptyTemporaryRoomAsync(RuntimeRoom room,
        bool force = false)
    {
        if (temporaryRooms is null || (!force && !room.IsTemporary) || !room.ActiveAdmissions.IsEmpty ||
            (!force && room.ReservedSeats(clock.GetUtcNow()) > 0)) return;
        // Completion is independent of the departing caller's HTTP cancellation.
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await temporaryRooms.DeleteAsync(room.ChannelId, completion.Token);
        room.RetireDeleted();
        state.Rooms.TryRemove(new KeyValuePair<Guid, RuntimeRoom>(room.ChannelId, room));
        state.Changed(room.ChannelId);
        try
        {
            await NetworkAsync(token => control.DeleteRoomAsync(room.Id, token), completion.Token);
            foreach (var admission in state.Admissions.Values.Where(admission => admission.RoomId == room.Id &&
                         admission.RevokedAt.HasValue))
                admission.RevocationConfirmed = true;
        }
        catch (MediaAccessException)
        {
            // Revoked signaling cannot reconnect; startup also reclaims obsolete SFU rooms.
        }
    }
}
