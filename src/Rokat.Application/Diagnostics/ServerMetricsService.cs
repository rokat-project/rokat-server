using Rokat.Application.Security;

namespace Rokat.Application.Diagnostics;

/// <summary>Restricts retained diagnostic history to the separate administrator session.</summary>
public sealed class ServerMetricsService(
    AdministrationService administration,
    IServerMetricsStore store,
    ServerMetricsOptions options,
    TimeProvider clock)
{
    public async Task<ServerMetricsSnapshot?> ReadLatestForAdministratorAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "diagnostics", cancellationToken: cancellationToken);
        return await store.ReadLatestAsync(RetentionBoundary(), cancellationToken);
    }

    public async Task<ServerMetricsPage> ReadPageForAdministratorAsync(string token, long after, int limit,
        Guid? processInstanceId = null,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "diagnostics", cancellationToken: cancellationToken);
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        if (limit is < 1 or > ServerMetricsOptions.MaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit), "The history page size must be between 1 and 1000.");
        return await store.ReadPageAsync(after, limit, RetentionBoundary(), processInstanceId, cancellationToken);
    }

    private DateTimeOffset RetentionBoundary()
    {
        return clock.GetUtcNow().AddDays(-options.RetentionDays);
    }
}
