namespace Rokat.Application.Diagnostics;

/// <summary>Bounds self-hosted diagnostics collection, history size and administrator page queries.</summary>
public sealed class ServerMetricsOptions
{
    /// <summary>Sets the initial collection state until an administrator saves a persistent override.</summary>
    public bool Enabled { get; set; } = true;

    public int CollectionIntervalSeconds { get; set; } = 10;
    public int RetentionDays { get; set; } = 7;
    public int MaximumBufferedSamples { get; set; } = 4096;
    public int MediaInventoryIntervalSeconds { get; set; } = 30;
    public int MediaInventoryDeadlineSeconds { get; set; } = 3;
    public int MediaInventoryConcurrency { get; set; } = 4;
    public string SfuPrometheusUrl { get; set; } = string.Empty;

    /// <summary>Enable only when Rokat has its own container network namespace; host traffic must not be attributed to Rokat.</summary>
    public bool CollectContainerNetwork { get; set; }

    public const int MaximumPageSize = 1000;

    public int MaximumSamples => Math.Min(MaximumBufferedSamples,
        checked((int)Math.Ceiling(TimeSpan.FromDays(RetentionDays).TotalSeconds / CollectionIntervalSeconds) + 1));

    public void Validate()
    {
        if (CollectionIntervalSeconds is < 5 or > 300)
            throw new InvalidOperationException("Rokat:Metrics:CollectionIntervalSeconds must be between 5 and 300.");
        if (MaximumBufferedSamples is < 1 or > 50000)
            throw new InvalidOperationException("Rokat:Metrics:MaximumBufferedSamples must be between 1 and 50000.");
        if (RetentionDays is < 1 or > 30)
            throw new InvalidOperationException("Rokat:Metrics:RetentionDays must be between 1 and 30.");
        if (MediaInventoryIntervalSeconds is < 5 or > 300)
            throw new InvalidOperationException(
                "Rokat:Metrics:MediaInventoryIntervalSeconds must be between 5 and 300.");
        if (MediaInventoryDeadlineSeconds is < 1 or > 10)
            throw new InvalidOperationException(
                "Rokat:Metrics:MediaInventoryDeadlineSeconds must be between 1 and 10.");
        if (MediaInventoryConcurrency is < 1 or > 8)
            throw new InvalidOperationException("Rokat:Metrics:MediaInventoryConcurrency must be between 1 and 8.");
        if (SfuPrometheusUrl.Length > 0 &&
            (!Uri.TryCreate(SfuPrometheusUrl, UriKind.Absolute, out var url)
             || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0
             || url.Query.Length > 0 || url.Fragment.Length > 0 || url.AbsolutePath != "/metrics"))
            throw new InvalidOperationException(
                "Rokat:Metrics:SfuPrometheusUrl must be an internal HTTP(S) /metrics URL without credentials or query parameters.");
    }
}
