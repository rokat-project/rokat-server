using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Stores forum activity and resolves edit recipients once per delivery batch.</summary>
internal sealed record ForumActivityPayload(Guid? PostId, TextMessageRecord? Message, bool PostDeleted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? EditedMessageId = null)
{
    [JsonIgnore]
    internal ForumMessageMentionsRecord? CurrentMentions { get; private set; }

    internal static async Task<Dictionary<Guid, ForumActivityPayload>> ReadBatchAsync(RokatDbContext db,
        IEnumerable<EventLog> entries, CancellationToken ct)
    {
        var activities = new Dictionary<Guid, ForumActivityPayload>();
        List<(Guid ForumId, Guid MessageId, ForumActivityPayload Activity)>? edits = null;
        foreach (var entry in entries)
        {
            if (entry.Type != ChannelEventType.ForumChanged || entry.Payload is null ||
                JsonSerializer.Deserialize<ForumActivityPayload>(entry.Payload) is not { } activity) continue;
            activities.Add(entry.EventId, activity);
            if (activity.EditedMessageId is { } id)
                (edits ??= []).Add((entry.ScopeId, id, activity));
        }

        if (edits is null) return activities;

        // As with published messages, replay and delayed delivery must not expose removed mentions.
        var ids = edits.Select(edit => edit.MessageId).Distinct().ToArray();
        var messages = await (from message in db.Messages.AsNoTracking()
                              join topic in db.ForumPosts.AsNoTracking() on message.ChannelId equals topic.Id
                              where !message.IsDeleted && ids.Contains(message.Id)
                              select new
                              {
                                  message.Id,
                                  message.ChannelId,
                                  topic.ForumId,
                                  message.Sequence,
                                  message.Version,
                                  message.MentionedProfileIdsJson
                              })
            .ToDictionaryAsync(row => row.Id, row => new
            {
                row.ChannelId,
                row.ForumId,
                Mentions = new ForumMessageMentionsRecord(row.Sequence, row.Version,
                    JsonSerializer.Deserialize<HashSet<Guid>>(row.MentionedProfileIdsJson) ?? [])
            }, ct);
        foreach (var (forumId, messageId, activity) in edits)
        {
            if (messages.TryGetValue(messageId, out var message) &&
                message.ChannelId == activity.PostId && message.ForumId == forumId)
                activity.CurrentMentions = message.Mentions;
        }

        return activities;
    }
}
