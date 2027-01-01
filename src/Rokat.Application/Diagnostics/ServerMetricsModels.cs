namespace Rokat.Application.Diagnostics;

public enum MetricAvailability
{
    Available,
    NotAvailable,
    Failed,
    WarmingUp
}

public sealed record MetricReading(
    string Name,
    string Source,
    string Unit,
    double? Value,
    DateTimeOffset? ObservedAt,
    MetricAvailability Availability);

public sealed record ServerMetricsSnapshot(
    long Sequence,
    Guid InstanceId,
    Guid ProcessInstanceId,
    DateTimeOffset CollectedAt,
    double WindowSeconds,
    IReadOnlyList<MetricReading> Metrics);

public sealed record ServerMetricsPage(
    IReadOnlyList<ServerMetricsSnapshot> Samples,
    long NextSequence,
    bool HasMore,
    Guid ProcessInstanceId,
    bool ResetRequired);

/// <summary>Retains process-local diagnostic history without exposing message content or credentials.</summary>
public interface IServerMetricsStore
{
    Task<ServerMetricsSnapshot> AppendAsync(ServerMetricsSnapshot snapshot, DateTimeOffset retainFrom,
        int maximumSamples, CancellationToken cancellationToken = default);

    Task<ServerMetricsSnapshot?> ReadLatestAsync(DateTimeOffset notBefore,
        CancellationToken cancellationToken = default);

    Task<ServerMetricsPage> ReadPageAsync(long after, int limit, DateTimeOffset notBefore,
        Guid? processInstanceId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Reads application database measurements for an explicit half-open collection window.</summary>
public interface IServerDatabaseMetricsReader
{
    Task<IReadOnlyList<MetricReading>> ReadAsync(DateTimeOffset from, DateTimeOffset through,
        CancellationToken cancellationToken = default);
}

/// <summary>Reads only the configured self-hosted SFU resource endpoint, keeping missing data distinct from measured zero.</summary>
public interface ISfuResourceMetricsReader
{
    /// <summary>Starts a fresh observation window after collection resumes so CPU deltas exclude the disabled period.</summary>
    void ResetWindow();

    Task<IReadOnlyList<MetricReading>> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed record MediaInventoryCollectionMetrics(
    DateTimeOffset ObservedAt,
    double DurationMilliseconds,
    long Attempts,
    long Failures,
    int Requests,
    bool Complete,
    string? FailureReason);
