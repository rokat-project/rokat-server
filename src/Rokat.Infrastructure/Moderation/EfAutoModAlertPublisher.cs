using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Publishes retry-safe server alert cards containing only metadata and a protected journal reference.</summary>
public static class EfAutoModAlertPublisher
{
    public static async Task PublishAsync(RokatDbContext database, Guid eventId, TimeProvider clock,
        CancellationToken ct)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var row = await database.AutoModEvents.SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (row is null)
        {
            await tx.CommitAsync(ct);
            return;
        }

        var actions = JsonSerializer.Deserialize<AutoModActionResultDto[]>(row.ActionsJson)!;
        var alertChannels = actions
            .Where(action => action is { Kind: AutoModActionKind.Alert, Status: "Pending", AlertChannelId: not null })
            .Select(action => action.AlertChannelId!.Value).Distinct().Order().ToArray();
        if (alertChannels.Length == 0)
        {
            await tx.CommitAsync(ct);
            return;
        }

        // Match ordinary publication: profile and channel locks precede the shared policy lock.
        if (!database.Database.IsSqlite()) await SessionMutationAccess.LockUsersAsync(database, [row.UserId], ct);
        foreach (var channelId in alertChannels) await database.LockChannelSequenceAsync(channelId, ct);
        await EfAutoModStore.LockPublicationSettingsAsync(database, ct);
        var enabled = await database.AutoModSettings.AnyAsync(settings => settings.Id == 1 && settings.Enabled, ct);
        var authorExists = enabled && await database.Users.AnyAsync(x => x.Id == row.UserId, ct);
        var result = new List<AutoModActionResultDto>();
        foreach (var action in actions)
        {
            if (action.Kind != AutoModActionKind.Alert || action.Status != "Pending" ||
                action.AlertChannelId is not { } channelId)
            {
                result.Add(action);
                continue;
            }

            if (!enabled)
            {
                result.Add(action with { Status = "Disabled" });
                continue;
            }

            var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, ct);
            if (channel is null || channel.IsArchived || channel.Type != ChannelType.Text ||
                !authorExists)
            {
                result.Add(action with { Status = "Unavailable" });
                continue;
            }

            var idBytes = SHA256.HashData(Encoding.UTF8.GetBytes(eventId + ":" + channelId));
            var clientId = new Guid(idBytes.AsSpan(0, 16));
            if (!await database.Messages.AnyAsync(x => x.AuthorId == row.UserId && x.ClientMessageId == clientId, ct))
            {
                // The original text is never copied into channel messages, replay payloads or search indexes.
                var text = $"AutoMod: {(row.Blocked ? "публикация заблокирована" : "обнаружено совпадение")}. " +
                           $"Событие {row.Id:D}. Подробности доступны в журнале автомодерации с учётом прав.";
                var now = clock.GetUtcNow();
                var message = new Message(Guid.NewGuid(), channelId, row.UserId, clientId,
                    Convert.ToHexString(idBytes), channel.AdvanceMessageSequence(), text, now,
                    kind: MessageKind.AutoModAlert, useMarkdown: false);
                database.Messages.Add(message);
                message.AttachAutoModEvent(eventId);
                await NewsChatEvents.AppendMessageCreatedAsync(database, message, channel.Type, now, ct);
                await database.SaveChannelChangesAsync(ct);
                var mapped = await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, null, ct);
                var entry = new EventLog(Guid.NewGuid(), channelId, channel.AdvanceEventSequence(),
                    ChannelEventType.MessageCreated, message.Id, now, now.AddHours(24),
                    JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(mapped)));
                database.EventLog.Add(entry);
                database.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
            }

            result.Add(action with { Status = "Applied" });
        }

        row.RecordDelivery(JsonSerializer.Serialize(result));
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
