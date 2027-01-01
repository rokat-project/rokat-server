using System.Diagnostics;
using Rokat.Application.Diagnostics;
using Rokat.Application.Persistence;
using Rokat.Server.Realtime;

namespace Rokat.Server.Diagnostics;

/// <summary>Collects bounded diagnostic snapshots in background scopes while isolating failures from application traffic.</summary>
public sealed class ServerMetricsWorker(
    IServiceScopeFactory scopeFactory,
    ServerMetricsOptions options,
    ServerMetricsCollectionControl collection,
    ServerInstance instance,
    ServerResourceMetrics resources,
    ServerActivityMetrics activity,
    ChannelSubscriptionRegistry subscriptions,
    IDatabaseProviderAdapter databaseProvider,
    TimeProvider clock,
    ILogger<ServerMetricsWorker> logger) : BackgroundService
{
    private readonly Guid _processInstanceId = Guid.NewGuid();

    private readonly string _databaseMetricSource =
        databaseProvider.Provider == DatabaseProvider.Sqlite ? "rokat.sqlite" : "rokat.mariadb";

    private IReadOnlyList<MetricReading>? _mediaReadings;
    private DateTimeOffset _nextMediaCollectionAt;
    private long? _resourceGeneration;
    private string? _mediaFailureReason;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await collection.WaitUntilEnabledAsync(stoppingToken);
                using var lease = await collection.BeginCollectionAsync(stoppingToken);
                if (lease is null) continue;
                _mediaReadings = null;
                _nextMediaCollectionAt = default;
                resources.ResetWindow();
                var previous = clock.GetUtcNow();
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.CollectionIntervalSeconds), clock);
                try
                {
                    while (await timer.WaitForNextTickAsync(lease.CancellationToken))
                    {
                        var now = clock.GetUtcNow();
                        var from = previous;
                        previous = now;
                        try
                        {
                            await CollectAsync(lease, from, now);
                        }
                        catch (OperationCanceledException) when (lease.CancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            SafeWorkerFailure.Write(logger, exception, "ServerDiagnosticsSnapshot");
                        }
                    }
                }
                catch (OperationCanceledException) when (lease.CancellationToken.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CollectAsync(ServerMetricsCollectionLease lease, DateTimeOffset from, DateTimeOffset now)
    {
        var cancellationToken = lease.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        var collectionStarted = Stopwatch.GetTimestamp();
        List<MetricReading> readings = [.. resources.Read(now), .. activity.ReadAndReset(now, lease.Generation)];
        var connections = subscriptions.GetRegisteredConnections();
        readings.Add(ServerResourceMetrics.Available("signalr.connections", "rokat.signalr", "count",
            connections.Count, now));
        readings.Add(ServerResourceMetrics.Available("signalr.profiles", "rokat.signalr", "count",
            connections.Select(item => item.UserId).Distinct().Count(), now));
        await using var scope = scopeFactory.CreateAsyncScope();
        try
        {
            readings.AddRange(await scope.ServiceProvider.GetRequiredService<IServerDatabaseMetricsReader>()
                .ReadAsync(from, now, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            SafeWorkerFailure.Write(logger, exception, "DatabaseDiagnostics");
            readings.Add(ServerResourceMetrics.Missing("database.readable", _databaseMetricSource,
                "boolean", MetricAvailability.Failed));
            foreach (var (name, unit) in DatabaseMeasurements)
                readings.Add(ServerResourceMetrics.Missing(name, _databaseMetricSource, unit,
                    MetricAvailability.Failed));
        }

        var inventory = scope.ServiceProvider.GetRequiredService<ServerMediaMetricsReader>();
        var resourceReader = scope.ServiceProvider.GetRequiredService<ISfuResourceMetricsReader>();
        if (_resourceGeneration != lease.Generation)
        {
            resourceReader.ResetWindow();
            _resourceGeneration = lease.Generation;
        }

        var resourceTask = resourceReader.ReadAsync(cancellationToken);
        if (_mediaReadings is null || now >= _nextMediaCollectionAt)
        {
            var mediaTask = inventory.ReadAsync(cancellationToken);
            await Task.WhenAll(mediaTask, resourceTask);
            _mediaReadings = await mediaTask;
            _nextMediaCollectionAt = now.AddSeconds(options.MediaInventoryIntervalSeconds);
            var failureReason = inventory.LastCollection?.FailureReason;
            if (failureReason is not null && failureReason != _mediaFailureReason)
                logger.LogWarning("SFU inventory collection degraded. Operation={Operation} FailureCode={FailureCode}",
                    "SFUInventory", failureReason);
            else if (failureReason is null && _mediaFailureReason is not null && logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("SFU inventory collection recovered. Operation={Operation}",
                    "SFUInventory");
            _mediaFailureReason = failureReason;
        }

        // Preserve the original observation timestamp between full inventories; cached counts must not look newly measured.
        readings.AddRange(_mediaReadings);
        readings.AddRange(await resourceTask);
        AddInventoryCost(readings, inventory.LastCollection, now);
        foreach (var (name, source, unit) in UnavailableMeasurements)
            readings.Add(ServerResourceMetrics.Missing(name, source, unit));
        readings.Add(ServerResourceMetrics.Available("diagnostics.collection.duration_ms",
            "rokat.diagnostics", "milliseconds",
            Stopwatch.GetElapsedTime(collectionStarted).TotalMilliseconds, clock.GetUtcNow()));
        var snapshot = new ServerMetricsSnapshot(0,
            instance.Id ?? throw new InvalidOperationException("Server instance is not initialized."),
            _processInstanceId, now,
            Math.Max(0, now.ToUnixTimeMilliseconds() - from.ToUnixTimeMilliseconds()) / 1000d, readings);
        await collection.AppendIfCurrentAsync(lease, scope.ServiceProvider.GetRequiredService<IServerMetricsStore>(),
            snapshot, now.AddDays(-options.RetentionDays), options.MaximumSamples, cancellationToken);
    }

    private static void AddInventoryCost(List<MetricReading> readings, MediaInventoryCollectionMetrics? collection,
        DateTimeOffset now)
    {
        const string source = "rokat.sfu.room_registry";
        if (collection is null)
        {
            foreach (var (name, unit) in InventoryMeasurements)
                readings.Add(ServerResourceMetrics.Missing(name, source, unit));
            return;
        }

        foreach (var (name, unit, value) in new[]
                 {
                     ("sfu.inventory.complete", "boolean", collection.Complete ? 1d : 0d),
                     ("sfu.inventory.duration_ms", "milliseconds", collection.DurationMilliseconds),
                     ("sfu.inventory.requests", "count", collection.Requests),
                     ("sfu.inventory.attempts_total", "count", collection.Attempts),
                     ("sfu.inventory.failures_total", "count", collection.Failures),
                     ("sfu.inventory.failure_percent", "percent", 100d * collection.Failures / collection.Attempts)
                 })
            readings.Add(ServerResourceMetrics.Available(name, source, unit, value, collection.ObservedAt));
        readings.Add(ServerResourceMetrics.Available("sfu.inventory.age_seconds", source, "seconds",
            Math.Max(0, (now - collection.ObservedAt).TotalSeconds), now));
    }

    private static readonly (string Name, string Unit)[] InventoryMeasurements =
    [
        ("sfu.inventory.complete", "boolean"), ("sfu.inventory.duration_ms", "milliseconds"),
        ("sfu.inventory.requests", "count"), ("sfu.inventory.attempts_total", "count"),
        ("sfu.inventory.failures_total", "count"), ("sfu.inventory.failure_percent", "percent"),
        ("sfu.inventory.age_seconds", "seconds")
    ];

    private static readonly (string Name, string Unit)[] DatabaseMeasurements =
    [
        ("chat.messages.created", "messages"), ("chat.messages.per_second", "messages/s"),
        ("outbox.events.pending", "events"), ("outbox.events.oldest_age_seconds", "seconds"),
        ("outbox.events.retry_attempts", "attempts")
    ];

    private static readonly (string Name, string Source, string Unit)[] UnavailableMeasurements =
    [
        ("process.network.sent_bytes", "rokat.process", "bytes"),
        ("process.network.received_bytes", "rokat.process", "bytes"),
        ("chat.confirmation.p50_ms", "rokat.clients", "milliseconds"),
        ("chat.confirmation.p95_ms", "rokat.clients", "milliseconds"),
        ("chat.delivery.p50_ms", "rokat.clients", "milliseconds"),
        ("chat.delivery.p95_ms", "rokat.clients", "milliseconds")
    ];
}
