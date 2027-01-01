using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Rejects custom reaction references that do not belong to the current server's active emoji catalogue.</summary>
internal static class ServerEmojiReference
{
    internal static async Task RequireAsync(RokatDbContext db, string? emoji, CancellationToken ct)
    {
        if (emoji is null || !emoji.StartsWith(":server:", StringComparison.Ordinal)) return;
        if (emoji.Length != 41 || !emoji.EndsWith(':') || !Guid.TryParseExact(emoji.AsSpan(8, 32), "N", out var id) ||
            !await db.ServerEmojis.AsNoTracking().AnyAsync(x => x.Id == id && x.DeletedAt == null, ct))
            throw new TextChannelException("MessageInvalid", "The server emoji is unavailable.");
    }
}
