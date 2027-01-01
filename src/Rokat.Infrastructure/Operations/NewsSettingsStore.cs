using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Operations;

/// <summary>Changes the announcement channel and records its new selection.</summary>
public sealed class NewsSettingsStore(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider clock)
{
    public async Task<ChannelAnnouncementResultDto> SetAnnouncementAsync(AdministrationPrincipal actor,
        Guid channelId, bool isAnnouncement, CancellationToken cancellationToken)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        // The administrative check locks ServerSettings, serializing changes to the singleton selection.
        var authorizedUserId = await AdministrationStoreAccess.RequireAsync(database, actor.SessionId,
            ChannelPermission.ManageServerSettings, clock, cancellationToken);
        if (authorizedUserId != actor.UserId) throw new SessionRevokedException();

        if (channelId == Guid.Empty) throw new ArgumentException("The channel identity is required.", nameof(channelId));

        var settings = await database.NewsChannelSettings.SingleOrDefaultAsync(item => item.Id == 1,
            cancellationToken);
        var selectedChannelId = settings?.ChannelId;
        var nextChannelId = isAnnouncement ? channelId : selectedChannelId;
        if (!isAnnouncement && selectedChannelId == channelId) nextChannelId = null;
        var selectionChanged = selectedChannelId != nextChannelId;
        Guid[] affectedChannelIds = selectionChanged && selectedChannelId is { } previousId && previousId != channelId
            ? [.. new[] { previousId, channelId }.Order()]
            : [channelId];

        // Serialize the transition with sends in either channel and with channel metadata changes.
        foreach (var affectedChannelId in affectedChannelIds)
            await database.LockChannelSequenceAsync(affectedChannelId, cancellationToken);

        var channels = await database.Channels.Where(item => affectedChannelIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        var channel = channels.SingleOrDefault(item => item.Id == channelId)
                      ?? throw new ArgumentException("The channel does not exist.", nameof(channelId));
        var permissions = await authorization.GetEffectiveAsync(actor.UserId, channelId, cancellationToken);
        if (!permissions.Has(ChannelPermission.ViewChannel))
            throw new ConnectionSecurityException("The announcement channel is not accessible.", "Forbidden");
        if (channel.Type != ChannelType.Text || (isAnnouncement && channel.IsArchived))
            throw new ArgumentException("An announcement channel must be an active text channel.", nameof(channelId));

        if (!selectionChanged)
        {
            await transaction.CommitAsync(cancellationToken);
            return new ChannelAnnouncementResultDto(isAnnouncement, channel.Version);
        }

        if (settings is null)
        {
            database.NewsChannelSettings.Add(new NewsChannelSetting(nextChannelId));
        }
        else
        {
            settings.Select(nextChannelId);
        }

        foreach (var affectedChannel in channels)
            SqliteChannelEventWriter.Append(database, affectedChannel, ChannelEventType.ChannelChanged,
                affectedChannel.Id == nextChannelId);

        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ChannelAnnouncementResultDto(isAnnouncement, channel.Version);
    }
}
