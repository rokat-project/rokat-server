using Microsoft.EntityFrameworkCore;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Serializes SQLite write transactions without blocking them on file storage operations.</summary>
public static class SqliteWriteGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async ValueTask<IDisposable?> EnterAsync(RokatDbContext database,
        CancellationToken cancellationToken = default)
    {
        if (!database.Database.IsSqlite()) return null;
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease();
    }

    /// <summary>Releases a SQLite write lease once after its transaction is disposed.</summary>
    private sealed class Lease : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Gate.Release();
        }
    }
}
