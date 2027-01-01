using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Converts optimistic database races to the channel conflict contract before any event can be published.</summary>
internal static class ChannelWriteConflict
{
    extension(RokatDbContext database)
    {
        /// <summary>Serializes sequence allocation after session locks and refreshes unchanged tracked channel snapshots.</summary>
        internal async Task LockChannelSequenceAsync(Guid channelId,
            CancellationToken ct)
        {
            if (database.Database.CurrentTransaction is null)
                throw new InvalidOperationException("Channel sequence allocation requires a write transaction.");
            if (!database.Database.IsSqlite())
                // The no-op update takes the same row lock as other channel writers without advancing its version.
                // SQLite already owns the database write gate; MariaDB otherwise lets different authors read one sequence.
                await database.Channels.Where(channel => channel.Id == channelId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(channel => channel.Version,
                        channel => channel.Version), ct);

            var tracked = database.ChangeTracker.Entries<Channel>()
                .SingleOrDefault(entry => entry.Entity.Id == channelId);
            if (tracked is { State: EntityState.Unchanged })
                await tracked.ReloadAsync(ct);
        }

        internal async Task<ChannelMutationTransaction> BeginChannelMutationAsync(CancellationToken ct, IsolationLevel? isolation = null)
        {
            var lease = await SqliteWriteGate.EnterAsync(database, ct);
            try
            {
                var transaction = isolation is { } level
                    ? await database.Database.BeginTransactionAsync(level, ct)
                    : await database.Database.BeginTransactionAsync(ct);
                return new ChannelMutationTransaction(database, transaction, lease);
            }
            catch
            {
                lease?.Dispose();
                throw;
            }
        }

        public async Task SaveChannelChangesAsync(CancellationToken cancellationToken)
        {
            try
            {
                await database.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException exception)
            {
                throw new TextChannelException("Conflict", "The channel state changed since it was loaded.", exception);
            }
        }
    }
}

/// <summary>Discards tracked mutations when their channel transaction fails or returns without a successful commit.</summary>
internal sealed class ChannelMutationTransaction(
    RokatDbContext database,
    IDbContextTransaction transaction,
    IDisposable? writeLease)
    : IAsyncDisposable
{
    private bool _committed;
    private int _disposed;

    public async Task CommitAsync(CancellationToken ct)
    {
        await transaction.CommitAsync(ct);
        _committed = true;
    }

    public Task RollbackAsync(CancellationToken ct)
    {
        return transaction.RollbackAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await transaction.DisposeAsync();
        }
        finally
        {
            if (!_committed) database.ChangeTracker.Clear();
            writeLease?.Dispose();
        }
    }
}
