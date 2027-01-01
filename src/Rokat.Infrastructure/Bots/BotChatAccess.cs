using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Rechecks the machine grant under the same locks and transaction as a chat mutation.</summary>
internal static class BotChatAccess
{
    public static async Task RequireAsync(RokatDbContext database, SessionPrincipal actor, Guid channelId,
        string scope, TimeProvider clock, CancellationToken ct)
    {
        if (!actor.IsBot)
        {
            await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
            return;
        }

        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Bot mutations require a write transaction.");
        var installation = await BotResourceAccess.RequireSessionAsync(database, BotPrincipal.FromSession(actor),
            clock, "The bot session is no longer valid.", ct);
        if (!await BotResourceAccess.ChannelAllowedAsync(database, installation, channelId, ct) ||
            !(JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? []).Contains(scope,
                StringComparer.Ordinal))
            throw new TextChannelException("BotPermissionNotGranted", "The integration has no grant for this action.");
    }

    public static async Task<bool> HasScopeAsync(RokatDbContext database, SessionPrincipal actor, string scope,
        CancellationToken ct)
    {
        if (!actor.IsBot) return true;
        var scopes = await database.BotInstallations.AsNoTracking()
            .Where(x => x.Id == actor.BotInstallationId && x.State == BotInstallationState.Active)
            .Select(x => x.PermissionsJson).SingleOrDefaultAsync(ct);
        return scopes is not null && (JsonSerializer.Deserialize<string[]>(scopes) ?? [])
            .Contains(scope, StringComparer.Ordinal);
    }
}
