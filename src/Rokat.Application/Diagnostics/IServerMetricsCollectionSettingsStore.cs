namespace Rokat.Application.Diagnostics;

/// <summary>Loads the optional collection preference and atomically authorizes and audits its durable updates.</summary>
public interface IServerMetricsCollectionSettingsStore
{
    Task<bool?> ReadAsync(CancellationToken cancellationToken = default);

    Task UpdateAsync(Guid administratorSessionId, UpdateServerMetricsCollectionRequest request,
        CancellationToken cancellationToken = default);
}
