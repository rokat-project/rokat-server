using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Persists connection references and unique admissions using the surrounding security transaction.</summary>
public sealed class EfConnectionLinkStore(RokatDbContext database) : IConnectionLinkStore
{
    public Task<TrackedConnectionLink?> FindAsync(Guid id, CancellationToken ct)
    {
        return FindCurrentAsync(database.ConnectionLinks.Local.FirstOrDefault(link => link.Id == id),
            () => database.ConnectionLinks.SingleOrDefaultAsync(link => link.Id == id, ct), ct);
    }

    public Task<TrackedConnectionLink?> FindByCodeAsync(string code, CancellationToken ct)
    {
        return FindCurrentAsync(database.ConnectionLinks.Local.FirstOrDefault(link => link.Code == code),
            () => database.ConnectionLinks.SingleOrDefaultAsync(link => link.Code == code, ct), ct);
    }

    private async Task<TrackedConnectionLink?> FindCurrentAsync(TrackedConnectionLink? link,
        Func<Task<TrackedConnectionLink?>> query,
        CancellationToken ct)
    {
        if (link is null) return await query();
        var entry = database.Entry(link);
        if (entry.State != EntityState.Unchanged) return link;

        await entry.ReloadAsync(ct);
        return entry.State == EntityState.Detached ? null : link;
    }

    public async Task AddAsync(TrackedConnectionLink link, CancellationToken ct)
    {
        await database.ConnectionLinks.AddAsync(link, ct);
    }

    public Task<long> CountUsesAsync(Guid linkId, CancellationToken ct)
    {
        return database.ConnectionLinkUses.LongCountAsync(use => use.LinkId == linkId, ct);
    }

    public async Task RecordUseAsync(Guid linkId, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        if (!await database.ConnectionLinkUses.AnyAsync(use => use.LinkId == linkId && use.UserId == userId, ct))
            await database.ConnectionLinkUses.AddAsync(new ConnectionLinkUse(linkId, userId, now), ct);
    }

    public async Task<ConnectionLinkStatisticsPage> ReadAsync(int page, CancellationToken ct)
    {
        var count = await database.ConnectionLinks.CountAsync(ct);
        var items = await database.ConnectionLinks.AsNoTracking().OrderByDescending(link => link.CreatedAt)
            .ThenBy(link => link.Id)
            .Skip(page * 20).Take(20).Select(link => new ConnectionLinkStatistics(link,
                database.ConnectionLinkUses.LongCount(use => use.LinkId == link.Id))).ToListAsync(ct);
        return new ConnectionLinkStatisticsPage(items, count);
    }
}
