using System.Diagnostics;
using System.Globalization;
using Rokat.Application.Diagnostics;

namespace Rokat.Server.Diagnostics;

/// <summary>Reads the process's Linux cgroup v2 and explicitly enabled container network namespace without using a Docker socket or host totals.</summary>
internal sealed class LinuxContainerMetrics(ServerMetricsOptions options, ILogger logger)
{
    private (double CpuSeconds, long Timestamp)? _previousCpu;
    private readonly HashSet<string> _failedGroups = new(StringComparer.Ordinal);

    public IReadOnlyList<MetricReading> Read(DateTimeOffset now)
    {
        var result = new List<MetricReading>();
        string? directory = null;
        var membershipReadFailed = false;
        if (OperatingSystem.IsLinux())
            try
            {
                var membership = File.ReadLines("/proc/self/cgroup")
                    .FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal));
                if (membership is not null)
                {
                    const string root = "/sys/fs/cgroup";
                    var candidate = Path.GetFullPath(Path.Combine(root, membership[3..].TrimStart('/')));
                    // A host root cgroup includes every workload. Compose opts in for a private container cgroup namespace.
                    if ((candidate == root && options.CollectContainerNetwork)
                        || candidate.StartsWith(root + "/", StringComparison.Ordinal)) directory = candidate;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                membershipReadFailed = true;
            }

        UpdateFailure("cgroup-membership", membershipReadFailed, membershipReadFailed || directory is not null);

        var memoryStart = result.Count;
        AddFile(result, directory, "memory.current", "container.memory_bytes", now);
        AddFile(result, directory, "memory.max", "container.memory_limit_bytes", now);
        var cpuStart = result.Count;
        AddCpu(result, directory, now);
        var networkStart = result.Count;
        AddNetwork(result, now);
        UpdateFailure(result, "memory", memoryStart, cpuStart);
        UpdateFailure(result, "cpu", cpuStart, networkStart);
        UpdateFailure(result, "network", networkStart, result.Count);
        return result;
    }

    private void UpdateFailure(List<MetricReading> readings, string group, int start, int end)
    {
        var failed = false;
        var recovered = false;
        for (var index = start; index < end; index++)
        {
            var availability = readings[index].Availability;
            failed |= availability == MetricAvailability.Failed;
            recovered |= availability == MetricAvailability.Available;
        }
        UpdateFailure(group, failed, recovered);
    }

    private void UpdateFailure(string group, bool failed, bool recovered)
    {
        if (failed && _failedGroups.Add(group))
            logger.LogWarning("Linux container metric collection failed. Operation={Operation} FailureCode={FailureCode} MetricGroup={MetricGroup}",
                "ContainerMetrics", "ReadFailed", group);
        else if (recovered && !failed && _failedGroups.Remove(group) && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Linux container metric collection recovered. Operation={Operation} MetricGroup={MetricGroup}",
                "ContainerMetrics", group);
    }

    private static void AddFile(List<MetricReading> result, string? directory, string file, string name,
        DateTimeOffset now)
    {
        const string source = "rokat.cgroup_v2";
        if (directory is null || !File.Exists(Path.Combine(directory, file)))
        {
            result.Add(ServerResourceMetrics.Missing(name, source, "bytes"));
            return;
        }

        try
        {
            var value = File.ReadAllText(Path.Combine(directory, file)).Trim();
            result.Add(value == "max"
                ? ServerResourceMetrics.Missing(name, source, "bytes")
                : ServerResourceMetrics.Available(name, source, "bytes", Parse(value), now));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException
                                              or OverflowException)
        {
            result.Add(ServerResourceMetrics.Missing(name, source, "bytes", MetricAvailability.Failed));
        }
    }

    private void AddCpu(List<MetricReading> result, string? directory, DateTimeOffset now)
    {
        const string source = "rokat.cgroup_v2";
        if (directory is null || !File.Exists(Path.Combine(directory, "cpu.stat")))
        {
            _previousCpu = null;
            foreach (var (name, unit) in CpuMeasurements) result.Add(ServerResourceMetrics.Missing(name, source, unit));
        }
        else
        {
            try
            {
                var fields = File.ReadLines(Path.Combine(directory, "cpu.stat"))
                    .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Where(parts => parts.Length == 2).ToDictionary(parts => parts[0], parts => Parse(parts[1]),
                        StringComparer.Ordinal);
                var cpuSeconds = fields["usage_usec"] / 1_000_000d;
                var timestamp = Stopwatch.GetTimestamp();
                double? cores = _previousCpu is { } previous && cpuSeconds >= previous.CpuSeconds &&
                                timestamp > previous.Timestamp
                    ? (cpuSeconds - previous.CpuSeconds) /
                      Stopwatch.GetElapsedTime(previous.Timestamp, timestamp).TotalSeconds
                    : null;
                _previousCpu = (cpuSeconds, timestamp);
                result.Add(ServerResourceMetrics.Available("container.cpu_seconds_total", source, "seconds", cpuSeconds,
                    now));
                result.Add(new MetricReading("container.cpu_cores", source, "cores", cores,
                    cores is null ? null : now,
                    cores is null ? MetricAvailability.WarmingUp : MetricAvailability.Available));
                foreach (var (field, name, unit, divisor) in new[]
                         {
                             ("throttled_usec", "container.cpu_throttled_seconds_total", "seconds", 1_000_000d),
                             ("nr_throttled", "container.cpu_throttled_periods_total", "count", 1d)
                         })
                    result.Add(fields.TryGetValue(field, out var value)
                        ? ServerResourceMetrics.Available(name, source, unit, value / divisor, now)
                        : ServerResourceMetrics.Missing(name, source, unit));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException
                                                  or OverflowException or KeyNotFoundException or ArgumentException)
            {
                _previousCpu = null;
                foreach (var (name, unit) in CpuMeasurements)
                    result.Add(ServerResourceMetrics.Missing(name, source, unit, MetricAvailability.Failed));
            }
        }

        if (directory is null || !File.Exists(Path.Combine(directory, "cpu.max")))
            result.Add(ServerResourceMetrics.Missing("container.cpu_quota_cores", source, "cores"));
        else
            try
            {
                var limits = File.ReadAllText(Path.Combine(directory, "cpu.max"))
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (limits.Length != 2) throw new FormatException("Invalid cgroup CPU quota.");
                if (limits[0] == "max")
                {
                    result.Add(ServerResourceMetrics.Missing("container.cpu_quota_cores", source, "cores"));
                }
                else
                {
                    var period = Parse(limits[1]);
                    if (period <= 0) throw new FormatException("Invalid cgroup CPU period.");
                    result.Add(ServerResourceMetrics.Available("container.cpu_quota_cores", source, "cores",
                        Parse(limits[0]) / period, now));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException
                                                  or OverflowException)
            {
                result.Add(ServerResourceMetrics.Missing("container.cpu_quota_cores", source, "cores",
                    MetricAvailability.Failed));
            }
    }

    private void AddNetwork(List<MetricReading> result, DateTimeOffset now)
    {
        const string source = "rokat.network_namespace";
        if (!OperatingSystem.IsLinux() || !options.CollectContainerNetwork)
        {
            result.Add(ServerResourceMetrics.Missing("container.network.sent_bytes", source, "bytes"));
            result.Add(ServerResourceMetrics.Missing("container.network.received_bytes", source, "bytes"));
            return;
        }

        try
        {
            double sent = 0, received = 0;
            var interfaces = 0;
            foreach (var line in File.ReadLines("/proc/self/net/dev"))
            {
                var separator = line.IndexOf(':');
                if (separator < 0 || line[..separator].Trim() == "lo") continue;
                var values = line[(separator + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length != 16) throw new FormatException("Invalid network interface counters.");
                received += Parse(values[0]);
                sent += Parse(values[8]);
                interfaces++;
            }

            if (interfaces == 0) throw new IOException("No container network interface counters are available.");
            result.Add(ServerResourceMetrics.Available("container.network.sent_bytes", source, "bytes", sent, now));
            result.Add(ServerResourceMetrics.Available("container.network.received_bytes", source, "bytes", received,
                now));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException
                                              or OverflowException)
        {
            result.Add(ServerResourceMetrics.Missing("container.network.sent_bytes", source, "bytes",
                MetricAvailability.Failed));
            result.Add(ServerResourceMetrics.Missing("container.network.received_bytes", source, "bytes",
                MetricAvailability.Failed));
        }
    }

    private static double Parse(string value)
    {
        return ulong.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static readonly (string Name, string Unit)[] CpuMeasurements =
    [
        ("container.cpu_seconds_total", "seconds"), ("container.cpu_cores", "cores"),
        ("container.cpu_throttled_seconds_total", "seconds"), ("container.cpu_throttled_periods_total", "count")
    ];
}
