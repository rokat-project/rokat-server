using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Contracts;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Bots;

/// <summary>Reads public resource identities for the narrow bot API without exposing administrative profile evidence.</summary>
internal static class BotResourceReads
{
    internal static async Task<BotMemberDto> MemberAsync(RokatDbContext db, Guid id, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsAnonymized, ct)
                   ?? throw new TextChannelException("ProfileNotFound", "The profile is unavailable.");
        var roles = await db.UserRoles.AsNoTracking().Where(x => x.UserId == id)
            .Select(x => x.RoleId).ToArrayAsync(ct);
        return new BotMemberDto(user.Id, user.DisplayName, roles,
            user.ProfileVersion, user.AboutMe, user.CustomStatus);
    }
}
