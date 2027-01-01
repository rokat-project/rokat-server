using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Rokat.Application.Diagnostics;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Diagnostics;

/// <summary>Reads committed application activity and durable work queues without loading message content.</summary>
public sealed class SqliteServerDatabaseMetricsReader(RokatDbContext database) : IServerDatabaseMetricsReader
{
    private readonly string _metricSource = database.Database.IsSqlite() ? "rokat.sqlite" : "rokat.mariadb";

    public async Task<IReadOnlyList<MetricReading>> ReadAsync(DateTimeOffset from, DateTimeOffset through,
        CancellationToken cancellationToken = default)
    {
        if (through <= from)
            throw new ArgumentOutOfRangeException(nameof(through), "The collection window must be positive.");
        var fromMilliseconds = from.ToUnixTimeMilliseconds();
        var throughMilliseconds = through.ToUnixTimeMilliseconds();
        if (throughMilliseconds <= fromMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(through),
                "The collection window must span at least one persisted millisecond.");
        var connection = database.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere) await database.Database.OpenConnectionAsync(cancellationToken);
        IDbContextTransaction? samplingTransaction = null;
        try
        {
            // SQLite text writes acquire this same immediate lock before assigning their event timestamp.
            // On SQLite, waiting for an in-flight commit keeps a pre-boundary event in its collection window.
            if (database.Database.CurrentTransaction is null)
                samplingTransaction = await database.Database.BeginTransactionAsync(cancellationToken);
            var readings = await ReadSnapshotAsync(fromMilliseconds, throughMilliseconds, through, cancellationToken);
            if (samplingTransaction is not null) await samplingTransaction.CommitAsync(cancellationToken);
            return readings;
        }
        finally
        {
            if (samplingTransaction is not null) await samplingTransaction.DisposeAsync();
            if (openedHere) await database.Database.CloseConnectionAsync();
        }
    }

    private async Task<IReadOnlyList<MetricReading>> ReadSnapshotAsync(long fromMilliseconds, long throughMilliseconds,
        DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        // A single statement reads one database snapshot containing only aggregate counters and timestamps.
        command.CommandText = """
                              SELECT
                                  (SELECT COUNT(*) FROM `EventLog`
                                      WHERE `Type` = @created AND `CreatedAt` >= @from AND `CreatedAt` < @through),
                                  (SELECT COUNT(*) FROM `OutboxEntries`),
                                  (SELECT MIN(e.`CreatedAt`) FROM `OutboxEntries` o
                                      JOIN `EventLog` e ON e.`EventId` = o.`EventId`),
                                  (SELECT COALESCE(SUM(`Attempts`), 0) FROM `OutboxEntries`)
                              """;
        AddParameter(command, "@created", (int)ChannelEventType.MessageCreated);
        // EF persists event times as floored Unix milliseconds; adjacent sample windows use that same precision.
        AddParameter(command, "@from", fromMilliseconds);
        AddParameter(command, "@through", throughMilliseconds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Database metrics did not return a result.");
        var messagesCreated = reader.GetInt64(0);
        var oldestOutboxAge = reader.IsDBNull(2)
            ? (double?)null
            : Math.Max(0, (observedAt - DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))).TotalSeconds);
        var windowSeconds = (throughMilliseconds - fromMilliseconds) / 1000d;
        return
        [
            Available("database.readable", "boolean", 1, observedAt),
            Available("chat.messages.created", "messages", messagesCreated, observedAt),
            Available("chat.messages.per_second", "messages/s", messagesCreated / windowSeconds, observedAt),
            Available("outbox.events.pending", "events", reader.GetInt64(1), observedAt),
            oldestOutboxAge is { } age
                ? Available("outbox.events.oldest_age_seconds", "seconds", age, observedAt)
                : Unavailable("outbox.events.oldest_age_seconds", "seconds"),
            Available("outbox.events.retry_attempts", "attempts", reader.GetInt64(3), observedAt)
        ];
    }

    private MetricReading Available(string name, string unit, double value, DateTimeOffset observedAt)
    {
        return new MetricReading(name, _metricSource, unit, value, observedAt, MetricAvailability.Available);
    }

    private MetricReading Unavailable(string name, string unit)
    {
        return new MetricReading(name, _metricSource, unit, null, null, MetricAvailability.NotAvailable);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
