using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Creates coherent read projections with provider-specific snapshot transactions.</summary>
public sealed partial class RokatDbContext
{
    internal bool IsReadSnapshotRequested { get; private set; }

    /// <summary>Reads related projections and permissions from one committed snapshot without reserving SQLite's writer slot.</summary>
    public async Task<IDbContextTransaction> BeginReadSnapshotAsync(CancellationToken cancellationToken = default)
    {
        IsReadSnapshotRequested = Database.IsSqlite();
        try
        {
            return await Database.BeginTransactionAsync(IsReadSnapshotRequested
                ? IsolationLevel.Serializable
                : IsolationLevel.RepeatableRead, cancellationToken);
        }
        finally
        {
            IsReadSnapshotRequested = false;
        }
    }
}
