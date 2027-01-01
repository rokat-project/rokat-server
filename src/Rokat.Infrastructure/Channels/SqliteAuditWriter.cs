using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Adds secret-free mutation records to the same transaction as channel and permission changes.</summary>
internal static class SqliteAuditWriter
{
    public static void Append(RokatDbContext database, Guid actorId, string action, Guid targetId,
        string? relatedName = null)
    {
        var targetName = database.Channels.Find(targetId)?.Name ??
                         database.ChangeTracker.Entries<Role>()
                             .FirstOrDefault(entry => entry.Entity.Id == targetId)?.Entity.Name ??
                         database.Roles.Find(targetId)?.Name;
        database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorId, "User." + action, targetId,
            DateTimeOffset.UtcNow, targetName, relatedName));
    }
}
