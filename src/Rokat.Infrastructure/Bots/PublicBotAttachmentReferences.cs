using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Bots;

/// <summary>Keeps public bot file references tied to the live attachment links of their channel message.</summary>
internal static class PublicBotAttachmentReferences
{
    private static IQueryable<BotResultAttachment> Detached(RokatDbContext database) =>
        database.BotResultAttachments.Where(link => database.BotInteractionResults.Any(result =>
            result.Id == link.ResultId && result.IsPublic && result.PublicMessageId != null &&
            !database.MessageAttachments.Any(attachment =>
                attachment.MessageId == result.PublicMessageId && attachment.FileId == link.FileId)));

    // The caller flushes the channel links first, then saves the matching removals in the same transaction.
    internal static async Task RemoveDetachedAsync(RokatDbContext database, IEnumerable<Message> messages,
        CancellationToken ct)
    {
        var ids = messages.Select(message => message.BotSourceId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return;
        var detached = await Detached(database).Where(link => ids.Contains(link.ResultId)).ToArrayAsync(ct);
        database.BotResultAttachments.RemoveRange(detached);
    }

    // Scan outside the file gate. A bot can replace its attachments before we enter, so recheck under the gate.
    internal static async Task RepairDetachedAsync(RokatDbContext database, CancellationToken ct)
    {
        var ids = await Detached(database).Select(link => link.ResultId).Take(128).ToArrayAsync(ct);
        if (ids.Length == 0) return;
        using var lease = await FileReferenceGate.EnterAsync(ct);
        await Detached(database).Where(link => ids.Contains(link.ResultId)).ExecuteDeleteAsync(ct);
    }
}
