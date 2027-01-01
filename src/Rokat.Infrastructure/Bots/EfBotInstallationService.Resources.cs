using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Bots;

/// <summary>Validates the explicit ordinary roles delegated by the consenting administrator.</summary>
public sealed partial class EfBotInstallationService
{
    private async Task RequireManageableRolesAsync(Guid actorId, IReadOnlyList<Guid>? requested,
        CancellationToken ct)
    {
        requested ??= [];
        if (requested.Count > 256 || requested.Any(x => x == Guid.Empty) ||
            requested.Distinct().Count() != requested.Count)
            throw new BotRuleException("BotGrantInvalid", "The delegated roles are invalid.");
        var protection = new AdministrationProtection(database);
        foreach (var id in requested)
        {
            var role = await database.Roles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
                       ?? throw new BotRuleException("BotGrantInvalid", "A delegated role is unavailable.");
            if (role.IncomingWebhookId.HasValue ||
                id == ChannelDefaults.CreatorRoleId || id == ChannelDefaults.EveryoneRoleId ||
                (role.PermissionMask & BotResourceGrantPolicy.ProtectedPermissions) != 0)
                throw new BotRuleException("BotGrantInvalid", "Administrative and machine roles cannot be delegated.");
            await protection.RequireRoleChangeAsync(actorId, id, role.PermissionMask, ct);
        }
    }
}
