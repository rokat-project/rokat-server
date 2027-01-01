using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using MediaQualityPolicy = Rokat.Contracts.Media.MediaQualityPolicy;
using ScreenSharePreset = Rokat.Contracts.Media.ScreenSharePreset;
using ServerMediaQualityDto = Rokat.Contracts.Media.ServerMediaQualityDto;
using UpdateServerMediaQualityRequest = Rokat.Contracts.Media.UpdateServerMediaQualityRequest;

namespace Rokat.Infrastructure.Media;

/// <summary>Atomically saves server quality limits, capped channel metadata and channel events; runtime reconciliation applies screen ceilings.</summary>
public sealed class SqliteServerMediaQualityStore(RokatDbContext database, TimeProvider? timeProvider = null)
    : IServerMediaQualityStore
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<ServerMediaQualityDto> ReadAsync(CancellationToken cancellationToken = default)
    {
        return database
            .ServerSettings.AsNoTracking()
            .Select(x => new ServerMediaQualityDto((ScreenSharePreset)x.MaximumScreenSharePreset,
                x.MaximumMicrophoneBitrateKbps,
                x.MediaQualityVersion)).SingleAsync(cancellationToken);
    }

    public async Task<ServerMediaQualityDto> UpdateAsync(Guid adminSessionId, UpdateServerMediaQualityRequest request,
        CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty || request.ExpectedVersion < 1 ||
            !Enum.IsDefined(request.MaximumScreenSharePreset) ||
            !MediaQualityPolicy.IsMicrophoneBitrate(request.MaximumMicrophoneBitrateKbps))
            throw new ArgumentException("The media quality limit is invalid.");
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        // Global limits and screen admission serialize through the same row, including on MariaDB.
        await database.Database.ExecuteSqlRawAsync(
            "UPDATE `ServerSettings` SET `MediaQualityVersion` = `MediaQualityVersion` WHERE `Id` = 1", ct);
        var actorId = await Security.AdministrationStoreAccess.RequireAsync(database, adminSessionId,
            ChannelPermission.ManageMediaSettings, _clock, ct);
        var settings = await database.ServerSettings.SingleAsync(ct);
        await database.Entry(settings).ReloadAsync(ct);
        if (settings.MediaQualityVersion != request.ExpectedVersion)
            throw new TextChannelException("Conflict", "Media quality settings changed since they were loaded.");
        var previousMicrophoneMaximum = settings.MaximumMicrophoneBitrateKbps;
        var previousVersion = settings.MediaQualityVersion;
        settings.SetMediaQuality((int)request.MaximumScreenSharePreset, request.MaximumMicrophoneBitrateKbps);
        if (settings.MediaQualityVersion == previousVersion)
        {
            await transaction.CommitAsync(ct);
            return new ServerMediaQualityDto(request.MaximumScreenSharePreset, request.MaximumMicrophoneBitrateKbps,
                settings.MediaQualityVersion);
        }

        var channelSnapshots =
            await database.Channels.AsNoTracking().Where(x => x.Type == ChannelType.Voice).ToListAsync(ct);
        await MediaWriteCoordinator.LockChannelsAsync(database, channelSnapshots.Select(x => x.Id), ct);
        if (previousMicrophoneMaximum != settings.MaximumMicrophoneBitrateKbps)
        {
            var current = MediaWriteCoordinator.RefreshTracked(database,
                await database.Channels.AsNoTracking().Where(x => x.Type == ChannelType.Voice).ToListAsync(ct),
                channel => channel.Id);
            foreach (var channel in current.Where(channel =>
                         MediaQualityPolicy.EffectiveMicrophoneBitrate(channel.MicrophoneBitrateKbps,
                             previousMicrophoneMaximum) !=
                         MediaQualityPolicy.EffectiveMicrophoneBitrate(channel.MicrophoneBitrateKbps,
                             settings.MaximumMicrophoneBitrateKbps)))
                SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
        }

        SqliteAuditWriter.Append(database, actorId, "MediaQualityChanged", settings.InstanceId);
        try
        {
            await database.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new TextChannelException("Conflict", "Media quality settings changed since they were loaded.",
                exception);
        }

        await transaction.CommitAsync(ct);
        return new ServerMediaQualityDto(request.MaximumScreenSharePreset, request.MaximumMicrophoneBitrateKbps,
            settings.MediaQualityVersion);
    }
}
