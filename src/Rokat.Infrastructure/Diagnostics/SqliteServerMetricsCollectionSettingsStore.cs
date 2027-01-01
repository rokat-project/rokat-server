using Microsoft.EntityFrameworkCore;
using Rokat.Application.Diagnostics;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Diagnostics;

/// <summary>Commits the administrator's metrics preference and audit record under the server settings write lock.</summary>
public sealed class SqliteServerMetricsCollectionSettingsStore(RokatDbContext database, TimeProvider clock)
    : IServerMetricsCollectionSettingsStore
{
    public Task<bool?> ReadAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings
            .AsNoTracking().Select(settings => settings.MetricsCollectionEnabled).SingleAsync(cancellationToken);
    }

    public async Task UpdateAsync(Guid administratorSessionId, UpdateServerMetricsCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A request identity is required.", nameof(request));
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        ServerSettings? settings = null;
        AuditEntry? audit = null;
        try
        {
            var actorId = await AdministrationStoreAccess.RequireAsync(database, administratorSessionId,
                ChannelPermission.ViewDiagnostics | ChannelPermission.ManageServerSettings, clock, cancellationToken);
            settings = await database.ServerSettings.SingleAsync(cancellationToken);
            await database.Entry(settings).ReloadAsync(cancellationToken);
            if (settings.MetricsCollectionEnabled != request.Enabled)
            {
                settings.SetMetricsCollectionEnabled(request.Enabled);
                audit = new AuditEntry(Guid.NewGuid(), actorId,
                    request.Enabled ? "Admin.MetricsCollectionEnabled" : "Admin.MetricsCollectionDisabled",
                    settings.InstanceId, clock.GetUtcNow());
                database.AuditEntries.Add(audit);
                await database.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (settings is not null) database.Entry(settings).State = EntityState.Detached;
            if (audit is not null) database.Entry(audit).State = EntityState.Detached;
            throw;
        }
    }
}
