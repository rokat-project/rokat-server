using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Diagnostics;
using Rokat.Infrastructure.Files;
using Rokat.Server.Configuration;

namespace Rokat.Server.Diagnostics;

/// <summary>Measures this Rokat process and its storage volume without attributing host or SFU resources to it.</summary>
public sealed class ServerResourceMetrics(RokatOptions settings, ILogger<ServerResourceMetrics>? logger = null)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private long? _previousTimestamp;
    private TimeSpan _previousCpu;
    private readonly ILogger _containerLogger = logger ?? NullLogger<ServerResourceMetrics>.Instance;
    private LinuxContainerMetrics _container = new(settings.Metrics, logger ?? NullLogger<ServerResourceMetrics>.Instance);

    public void ResetWindow()
    {
        _previousTimestamp = null;
        _previousCpu = TimeSpan.Zero;
        _container = new LinuxContainerMetrics(settings.Metrics, _containerLogger);
    }

    public IReadOnlyList<MetricReading> Read(DateTimeOffset now)
    {
        var result = new List<MetricReading>();
        try
        {
            using var process = Process.GetCurrentProcess();
            var timestamp = Stopwatch.GetTimestamp();
            var cpu = process.TotalProcessorTime;
            var elapsed = _previousTimestamp is { } previous
                ? Stopwatch.GetElapsedTime(previous, timestamp).TotalSeconds
                : 0;
            var cores = elapsed > 0 ? Math.Max(0, (cpu - _previousCpu).TotalSeconds / elapsed) : (double?)null;
            // One fully used CPU core is 100% for both Rokat and SFU, independent of host size or rounded .NET CPU count.
            result.Add(new MetricReading("process.cpu_percent", "rokat.process.one_core", "percent", cores * 100,
                cores is null ? null : now,
                cores is null ? MetricAvailability.WarmingUp : MetricAvailability.Available));
            result.Add(new MetricReading("process.cpu_cores", "rokat.process", "cores", cores,
                cores is null ? null : now,
                cores is null ? MetricAvailability.WarmingUp : MetricAvailability.Available));
            _previousTimestamp = timestamp;
            _previousCpu = cpu;
            result.Add(Available("process.working_set_bytes", "rokat.process", "bytes", process.WorkingSet64, now));
            result.Add(Available("process.private_memory_bytes", "rokat.process", "bytes", process.PrivateMemorySize64,
                now));
            result.Add(Available("process.cpu_seconds_total", "rokat.process", "seconds", cpu.TotalSeconds, now));
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception
                                              or PlatformNotSupportedException)
        {
            _previousTimestamp = null;
            result.Add(Missing("process.cpu_percent", "rokat.process.one_core", "percent", MetricAvailability.Failed));
            result.Add(Missing("process.cpu_cores", "rokat.process", "cores", MetricAvailability.Failed));
            result.Add(Missing("process.cpu_seconds_total", "rokat.process", "seconds", MetricAvailability.Failed));
            result.Add(Missing("process.working_set_bytes", "rokat.process", "bytes", MetricAvailability.Failed));
            result.Add(Missing("process.private_memory_bytes", "rokat.process", "bytes", MetricAvailability.Failed));
        }

        result.Add(Available("process.uptime_seconds", "rokat.process", "seconds",
            Stopwatch.GetElapsedTime(_started).TotalSeconds, now));
        result.AddRange(_container.Read(now));
        var directory = Path.GetFullPath(settings.DataDirectory);
        AddFile(result, "database.file_bytes", Path.Combine(directory, "rokat.db"), now);
        AddFile(result, "database.wal_bytes", Path.Combine(directory, "rokat.db-wal"), now);
        AddFile(result, "database.shm_bytes", Path.Combine(directory, "rokat.db-shm"), now);
        if (StorageVolumeInfo.Read(directory) is { } volume)
            result.Add(Available("storage.available_bytes", "rokat.storage", "bytes",
                volume.AvailableBytes, now));
        else
            result.Add(Missing("storage.available_bytes", "rokat.storage", "bytes", MetricAvailability.Failed));

        return result;
    }

    private static void AddFile(List<MetricReading> result, string name, string path, DateTimeOffset now)
    {
        try
        {
            var file = new FileInfo(path);
            result.Add(Available(name, "rokat.storage", "bytes", file.Exists ? file.Length : 0, now));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            result.Add(Missing(name, "rokat.storage", "bytes", MetricAvailability.Failed));
        }
    }

    internal static MetricReading
        Available(string name, string source, string unit, double value, DateTimeOffset now)
    {
        return new MetricReading(name, source, unit, value, now, MetricAvailability.Available);
    }

    internal static MetricReading Missing(string name, string source, string unit,
        MetricAvailability availability = MetricAvailability.NotAvailable)
    {
        return new MetricReading(name, source, unit, null, null, availability);
    }
}
