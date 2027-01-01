using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Resolves channel ancestry for moderation exemptions in publication and simulation.</summary>
internal static class AutoModChannelExemptions
{
    public static async Task<HashSet<Guid>> AncestorsAsync(RokatDbContext database, Guid scopeId, CancellationToken ct)
    {
        var ancestors = new HashSet<Guid> { scopeId };
        var parent = await database.Channels.AsNoTracking().Where(x => x.Id == scopeId).Select(x => x.ParentId)
            .SingleOrDefaultAsync(ct);
        while (parent is { } id && ancestors.Add(id))
            parent = await database.Channels.AsNoTracking().Where(x => x.Id == id).Select(x => x.ParentId)
                .SingleOrDefaultAsync(ct);
        return ancestors;
    }

    public static bool IsExempt(IEnumerable<Guid> excluded, HashSet<Guid> ancestors) =>
        excluded.Any(ancestors.Contains);
}
