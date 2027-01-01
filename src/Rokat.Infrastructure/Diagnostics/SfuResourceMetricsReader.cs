using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Rokat.Application.Diagnostics;

namespace Rokat.Infrastructure.Diagnostics;

/// <summary>Scrapes bounded, read-only local SFU Prometheus samples through its own pool and preserves resource provenance.</summary>
public sealed partial class SfuResourceMetricsReader(ServerMetricsOptions options, TimeProvider clock)
    : ISfuResourceMetricsReader, IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        MaxConnectionsPerServer = 1,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private (double CpuSeconds, double StartedAt, long Timestamp)? _previous;
    private const int MaximumResponseCharacters = 2 * 1024 * 1024;

    public void ResetWindow()
    {
        _previous = null;
    }

    public async Task<IReadOnlyList<MetricReading>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(options.SfuPrometheusUrl)) return Missing(MetricAvailability.NotAvailable);
        var started = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        using var collection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            using var response = await _http.GetAsync(options.SfuPrometheusUrl,
                HttpCompletionOption.ResponseHeadersRead, collection.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumResponseCharacters)
                throw new IOException("The SFU metrics response exceeds the diagnostic budget.");
            await using var stream = await response.Content.ReadAsStreamAsync(collection.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var characters = 0;
            // Read fixed buffers before parsing: an unbounded line or response must not allocate without a limit.
            var buffer = new char[4096];
            var content = new System.Text.StringBuilder();
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), collection.Token).ConfigureAwait(false)) > 0)
            {
                characters = checked(characters + read);
                if (characters > MaximumResponseCharacters)
                    throw new IOException("The SFU metrics response exceeds the diagnostic budget.");
                content.Append(buffer, 0, read);
            }

            var samples = ParseSamples(content.ToString());

            collection.Token.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            var result = new List<MetricReading>();
            foreach (var (name, source, unit, key) in Measurements)
                result.Add(samples.TryGetValue(key, out var value)
                    ? Available(name, source, unit, value, now)
                    : Missing(name, source, unit, MetricAvailability.NotAvailable));
            var timestamp = Stopwatch.GetTimestamp();
            if (samples.TryGetValue("process_cpu_seconds_total", out var cpu)
                && samples.TryGetValue("process_start_time_seconds", out var processStarted))
            {
                double? cores = _previous is { } previous && previous.StartedAt.Equals(processStarted)
                                                          && cpu >= previous.CpuSeconds &&
                                                          timestamp > previous.Timestamp
                    ? (cpu - previous.CpuSeconds) / Stopwatch.GetElapsedTime(previous.Timestamp, timestamp).TotalSeconds
                    : null;
                result.Add(new MetricReading("sfu.cpu_percent", "rokat.sfu.process.one_core", "percent", cores * 100,
                    cores is null ? null : now,
                    cores is null ? MetricAvailability.WarmingUp : MetricAvailability.Available));
                result.Add(new MetricReading("sfu.cpu_cores", "rokat.sfu.process", "cores", cores,
                    cores is null ? null : now,
                    cores is null ? MetricAvailability.WarmingUp : MetricAvailability.Available));
                _previous = (cpu, processStarted, timestamp);
            }
            else
            {
                _previous = null;
                result.Add(Missing("sfu.cpu_percent", "rokat.sfu.process.one_core", "percent",
                    MetricAvailability.NotAvailable));
                result.Add(Missing("sfu.cpu_cores", "rokat.sfu.process", "cores", MetricAvailability.NotAvailable));
            }

            result.Add(Available("sfu.metrics.success", "rokat.sfu.metrics", "boolean", 1, now));
            result.Add(Available("sfu.metrics.duration_ms", "rokat.sfu.metrics", "milliseconds",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, now));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
                                              or OverflowException or RegexMatchTimeoutException)
        {
            _previous = null;
            var result = Missing(MetricAvailability.Failed).ToList();
            var now = clock.GetUtcNow();
            result.Add(Available("sfu.metrics.success", "rokat.sfu.metrics", "boolean", 0, now));
            result.Add(Available("sfu.metrics.duration_ms", "rokat.sfu.metrics", "milliseconds",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, now));
            return result;
        }
    }

    internal static Dictionary<string, double> ParseSamples(string content)
    {
        var samples = new Dictionary<string, double>(StringComparer.Ordinal);
        var text = content.AsSpan();
        foreach (var range in text.Split('\n'))
        {
            var line = text[range];
            var delimiter = line.IndexOfAny(' ', '\t', '{');
            var metricName = delimiter < 0 ? line : line[..delimiter];
            var key = metricName switch
            {
                "process_cpu_seconds_total" => "process_cpu_seconds_total",
                "process_start_time_seconds" => "process_start_time_seconds",
                "process_resident_memory_bytes" => "process_resident_memory_bytes",
                _ => null
            };
            if (key is null) continue;

            var (offset, length) = range.GetOffsetAndLength(content.Length);
            var sample = SampleLine().Match(content, offset, length);
            if (!sample.Success) continue;
            if (!double.TryParse(sample.Groups["value"].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var value)
                || !double.IsFinite(value) || value < 0)
                throw new IOException("An SFU resource metric is invalid.");
            samples[key] = value;
        }
        return samples;
    }

    private static readonly (string Name, string Source, string Unit, string Key)[] Measurements =
    [
        ("sfu.cpu_seconds_total", "rokat.sfu.process", "seconds", "process_cpu_seconds_total"),
        ("sfu.process_started_unix_seconds", "rokat.sfu.process", "seconds", "process_start_time_seconds"),
        ("sfu.memory_bytes", "rokat.sfu.process.rss", "bytes", "process_resident_memory_bytes")
    ];

    private static MetricReading Available(string name, string source, string unit, double value, DateTimeOffset now)
    {
        return new MetricReading(name, source, unit, value, now, MetricAvailability.Available);
    }

    private static MetricReading Missing(string name, string source, string unit, MetricAvailability availability)
    {
        return new MetricReading(name, source, unit, null, null, availability);
    }

    private static IReadOnlyList<MetricReading> Missing(MetricAvailability availability)
    {
        return (MetricReading[])
        [
            .. Measurements.Select(item => Missing(item.Name, item.Source, item.Unit, availability)),
            Missing("sfu.cpu_percent", "rokat.sfu.process.one_core", "percent", availability),
            Missing("sfu.cpu_cores", "rokat.sfu.process", "cores", availability)
        ];
    }

    [GeneratedRegex(
        "^(?<name>[a-zA-Z_:][a-zA-Z0-9_:]*)(?:\\{(?<labels>(?:[^\"}\\\\]|\\\\.|\"(?:[^\"\\\\]|\\\\.)*\")*)\\})?[ \\t]+(?<value>[^ \\t\\r]+)(?:[ \\t]+[^ \\t\\r]+)?[ \\t\\r]*$",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SampleLine();

    public void Dispose()
    {
        _http.Dispose();
    }
}
