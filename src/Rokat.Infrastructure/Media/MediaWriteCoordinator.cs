using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Media;

/// <summary>Serializes durable media mutations on sorted channel rows and refreshes tracked snapshots after acquiring their database locks.</summary>
internal static class MediaWriteCoordinator
{
    private static readonly ConditionalWeakTable<RokatDbContext, HeldLocks> Locks = new();

    public static async Task LockChannelsAsync(RokatDbContext database, IEnumerable<Guid> channelIds,
        CancellationToken ct)
    {
        if (database.Database.IsSqlite()) return; // SQLite's non-deferred write transaction already serializes writers.
        var held = CurrentLocks(database);
        foreach (var channelId in channelIds.Distinct().OrderBy(id => id.ToString("N"), StringComparer.Ordinal))
        {
            if (held.Channels.Contains(channelId)) continue;
            if (held.Channels.Any(id => string.CompareOrdinal(id.ToString("N"), channelId.ToString("N")) > 0))
                throw new InvalidOperationException(
                    "Affected media channels must be locked together in their canonical order.");
            await LockRowAsync(database, channelId, ct);
            held.Channels.Add(channelId);
        }
    }

    public static List<T> RefreshTracked<T, TKey>(RokatDbContext database, IEnumerable<T> snapshots, Func<T, TKey> key)
        where T : class where TKey : notnull
    {
        database.ChangeTracker.DetectChanges();
        var tracked = database.ChangeTracker.Entries<T>().ToDictionary(entry => key(entry.Entity));
        var result = new List<T>();
        foreach (var snapshot in snapshots)
            if (!tracked.TryGetValue(key(snapshot), out var entry))
            {
                database.Attach(snapshot);
                result.Add(snapshot);
            }
            else
            {
                // A parent command may already have staged its own revoke or restriction.
                // Refresh only identity-resolved reads, preserving changes in this transaction.
                if (entry.State == EntityState.Unchanged)
                {
                    entry.CurrentValues.SetValues(snapshot);
                    entry.OriginalValues.SetValues(snapshot);
                    entry.State = EntityState.Unchanged;
                }

                result.Add(entry.Entity);
            }

        return result;
    }

    private static HeldLocks CurrentLocks(RokatDbContext database)
    {
        var transaction = database.Database.CurrentTransaction ??
                          throw new InvalidOperationException("Media write locks require an enclosing transaction.");
        var held = Locks.GetValue(database, _ => new HeldLocks());
        if (held.TransactionId == transaction.TransactionId) return held;

        held.TransactionId = transaction.TransactionId;
        held.Channels.Clear();
        return held;
    }

    private static async Task LockRowAsync(RokatDbContext database, Guid id, CancellationToken ct)
    {
        var connection = database.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = database.Database.CurrentTransaction!.GetDbTransaction();
        // Serialize mutations on the affected channel row.
        command.CommandText = "SELECT `Id` FROM `Channels` WHERE `Id` = @rokat_media_id FOR UPDATE";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@rokat_media_id";
        parameter.DbType = DbType.Guid;
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
        }
    }

    /// <summary>Remembers only locks owned by the context's current transaction, allowing reentrant rotation without changing lock order.</summary>
    private sealed class HeldLocks
    {
        public Guid TransactionId { get; set; }
        public HashSet<Guid> Channels { get; } = [];
    }
}
