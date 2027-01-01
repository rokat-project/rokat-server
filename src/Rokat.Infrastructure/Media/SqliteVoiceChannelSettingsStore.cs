using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using MediaQualityPolicy = Rokat.Contracts.Media.MediaQualityPolicy;

namespace Rokat.Infrastructure.Media;

/// <summary>Changes voice capacity without modifying existing media sessions or the current room generation.</summary>
public sealed class SqliteVoiceChannelSettingsStore(RokatDbContext database, TimeProvider? clock = null,
    Rokat.Application.Operations.ServerRuntimeSettingsControl? runtime = null)
    : IVoiceChannelSettingsStore
{
    private readonly TimeProvider _timeProvider = clock ?? TimeProvider.System;

    public async Task<VoiceChannelSettings> GetAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        var channel = await RequireAsync(principal, channelId, cancellationToken);
        return await SnapshotAsync(channel, cancellationToken);
    }

    public async Task<VoiceChannelSettings> UpdateAsync(SessionPrincipal principal,
        UpdateVoiceChannelSettingsCommand command,
        CancellationToken cancellationToken = default)
    {
        return await UpdateCoreAsync(principal, principal.UserId, command, cancellationToken);
    }

    public Task<VoiceChannelSettings> UpdateAdministratorAsync(Guid actorId, UpdateVoiceChannelSettingsCommand command,
        CancellationToken cancellationToken = default)
    {
        return UpdateCoreAsync(null, actorId, command, cancellationToken);
    }

    private async Task<VoiceChannelSettings> UpdateCoreAsync(SessionPrincipal? principal, Guid actorId,
        UpdateVoiceChannelSettingsCommand command,
        CancellationToken cancellationToken)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        Channel? channel = null;
        if (principal is not null)
            channel = await RequireAsync(principal, command.ChannelId, cancellationToken, true);
        else
            actorId = await Security.AdministrationStoreAccess.RequireAsync(database, actorId,
                ChannelPermission.ManageChannels, _timeProvider, cancellationToken);
        if (command.RequestId == Guid.Empty || command.ExpectedVersion < 1 || command.MaxParticipants is <= 0 ||
            !MediaQualityPolicy.IsMicrophoneBitrate(command.MicrophoneBitrateKbps))
            throw new TextChannelException("InvalidRequest", "The voice limit is invalid.");
        channel ??= await ReadChannelAsync(command.ChannelId, true, cancellationToken);
        var ceilings = await VoiceSettingsCeilings.ReadAsync(database, cancellationToken);
        var decision = VoiceChannelSettingsPolicy.Evaluate(channel, command.ExpectedVersion, command.MaxParticipants,
            command.MicrophoneBitrateKbps, ceilings.Bitrate, ceilings.Participants);
        if (decision != VoiceSettingsDecision.Allowed)
            throw new TextChannelException(decision.ToString(), decision switch
            {
                VoiceSettingsDecision.Forbidden => "Use administrator AFK settings for this room.",
                VoiceSettingsDecision.Conflict => "The channel changed since it was loaded.",
                VoiceSettingsDecision.MediaQualityExceeded => "Microphone quality exceeds the server limit.",
                _ => "The voice settings are invalid."
            });
        if (channel.MaxParticipants != command.MaxParticipants ||
            channel.MicrophoneBitrateKbps != command.MicrophoneBitrateKbps)
        {
            channel.ConfigureVoiceSettings(command.MaxParticipants, command.MicrophoneBitrateKbps);
            SqliteAuditWriter.Append(database, actorId, "VoiceChannelSettingsChanged", channel.Id);
            SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
            try
            {
                await database.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException exception)
            {
                throw new TextChannelException("Conflict", "The channel changed since it was loaded.", exception);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return await SnapshotAsync(channel, cancellationToken);
    }

    private async Task<VoiceChannelSettings> SnapshotAsync(Channel channel, CancellationToken ct)
    {
        var ceilings = await VoiceSettingsCeilings.ReadAsync(database, ct);
        return new VoiceChannelSettings(channel.Id, channel.MaxParticipants, channel.Version,
            channel.MicrophoneBitrateKbps,
            MediaQualityPolicy.EffectiveMicrophoneBitrate(channel.MicrophoneBitrateKbps, ceilings.Bitrate), ceilings.Bitrate,
            runtime?.Current.VoiceRoomCapacity ?? 16,
            ceilings.Participants);
    }

    private async Task<Channel> RequireAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken, bool tracking = false)
    {
        var session = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == principal.SessionId &&
            x.UserId == principal.UserId, cancellationToken);
        if (session is null || !session.IsUsable(_timeProvider.GetUtcNow())) throw new SessionRevokedException();
        var channel = await ReadChannelAsync(channelId, tracking, cancellationToken);
        if (channel.IsAfk)
            throw new TextChannelException("Forbidden", "The AFK room has no voice settings.");
        var permissions =
            await new SqliteChannelAuthorizationStore(database).GetEffectiveAsync(principal.UserId, channelId,
                cancellationToken);
        if (!permissions.Has(ChannelPermission.ViewChannel) ||
            (!permissions.Has(ChannelPermission.ManageChannels) && !permissions.Has(ChannelPermission.ManageChannel)))
            throw new TextChannelException("Forbidden", "Channel management permission is required.");
        return channel.Type != ChannelType.Voice
            ? throw new TextChannelException("InvalidRequest", "The channel is not a voice channel.")
            : channel;
    }

    private async Task<Channel> ReadChannelAsync(Guid channelId, bool tracking, CancellationToken cancellationToken)
    {
        // Reload an existing tracked snapshot; a fresh context needs only its initial tracked query.
        if (tracking && database.ChangeTracker.Entries<Channel>()
                .SingleOrDefault(entry => entry.Entity.Id == channelId) is { } tracked)
        {
            await tracked.ReloadAsync(cancellationToken);
            if (tracked.State is not (EntityState.Detached or EntityState.Added)) return tracked.Entity;
        }

        var query = tracking ? database.Channels : database.Channels.AsNoTracking();
        return await query.SingleOrDefaultAsync(channel => channel.Id == channelId, cancellationToken)
               ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
    }
}
