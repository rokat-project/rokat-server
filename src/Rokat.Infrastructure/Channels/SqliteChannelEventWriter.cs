using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Appends structural and permission events to the same database transaction as their mutation.</summary>
internal static class SqliteChannelEventWriter
{
    private static readonly TimeSpan EventRetention = TimeSpan.FromHours(24);

    public static async Task<bool> IsAnnouncementChannelAsync(RokatDbContext database, Channel channel,
        CancellationToken cancellationToken)
    {
        return channel.Type == ChannelType.Text && await database.NewsChannelSettings.AsNoTracking()
            .AnyAsync(setting => setting.Id == 1 && setting.ChannelId == channel.Id, cancellationToken);
    }

    public static void Append(RokatDbContext database, Channel channel, ChannelEventType type,
        bool isAnnouncement = false)
    {
        AppendCore(database, channel, type, isAnnouncement);
    }

    public static void AppendAfterVersionChange(RokatDbContext database, Channel channel,
        ChannelEventType type, long previousVersion, bool isAnnouncement = false)
    {
        AppendCore(database, channel, type, isAnnouncement, previousVersion);
    }

    /// <summary>Publishes a batch mutation's final revision without incrementing it again.</summary>
    public static void AppendAtCurrentVersion(RokatDbContext database, Channel channel,
        ChannelEventType type, bool isAnnouncement = false)
    {
        AppendCore(database, channel, type, isAnnouncement, currentVersion: true);
    }

    private static void AppendCore(RokatDbContext database, Channel channel, ChannelEventType type,
        bool isAnnouncement, long? previousVersion = null, bool currentVersion = false)
    {
        if (type is not (ChannelEventType.ChannelChanged or ChannelEventType.PermissionChanged))
            throw new ArgumentOutOfRangeException(nameof(type));

        var sequence = currentVersion ? channel.AdvanceEventSequence() : previousVersion.HasValue
            ? channel.ReserveEventSequenceAfterVersionChange(previousVersion.Value)
            : channel.AdvanceStructuralEventSequence();
        var now = DateTimeOffset.UtcNow;
        var payload = type == ChannelEventType.PermissionChanged
            ? new TextChannelEventPayload(null, channel.Version)
            : new TextChannelEventPayload(TextChannelProjection.ForEvent(channel, isAnnouncement), null);
        var entry = new EventLog(Guid.NewGuid(), channel.Id, sequence, type, null, now,
            now.Add(EventRetention), JsonSerializer.Serialize(payload));
        database.EventLog.Add(entry);
        database.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
    }

    public static void AppendPermissionChanged(RokatDbContext database, Channel channel)
    {
        Append(database, channel, ChannelEventType.PermissionChanged);
    }

    public static async Task AppendPermissionChangedToAllAsync(RokatDbContext database,
        CancellationToken cancellationToken = default)
    {
        var channels = await database.Channels.ToListAsync(cancellationToken);
        foreach (var channel in channels) AppendPermissionChanged(database, channel);
    }
}
