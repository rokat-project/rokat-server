using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Channels;
using Rokat.Server.Channels;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Delivers pending text events and records durable success or retry state.</summary>
public sealed class TextEventOutboxDispatcher(
    ITextEventOutboxStore store,
    ITextEventPublisher publisher,
    TimeProvider timeProvider,
    ILogger<TextEventOutboxDispatcher>? logger = null)
{
    private const int BatchSize = 50;
    private const int MaximumDrainBatches = 8;
    private static readonly TimeSpan DrainTimeBudget = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly long FailureLogInterval = Stopwatch.Frequency * 30;
    private static long _nextFailureLogAt;
    private static long _nextRecoveryLogAt;
    private static long _suppressedFailureCount;
    private readonly ILogger<TextEventOutboxDispatcher> _logger =
        logger ?? NullLogger<TextEventOutboxDispatcher>.Instance;

    /// <summary>Returns true when delivery reaches its batch or time limit and should resume promptly.</summary>
    public async Task<bool> DispatchDrainAsync(
        TextEventOutboxCursor cursor, CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetTimestamp();
        cursor.ResetExclusions();
        try
        {
            for (var batches = 1; batches <= MaximumDrainBatches; batches++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await DispatchBatchAsync(cursor, startedAt, cancellationToken);
                if (result.Read == 0) return false;

                if (result.BudgetReached || timeProvider.GetElapsedTime(startedAt) >= DrainTimeBudget)
                    return true;

                // A fair selection may underfill while a busy scope still has pending events.
                // Continue until the store has no due work, within a bounded scoped unit of work.
                await Task.Yield();
            }

            return true;
        }
        finally
        {
            cursor.ResetExclusions();
        }
    }

    private async Task<BatchResult> DispatchBatchAsync(
        TextEventOutboxCursor cursor, long startedAt, CancellationToken cancellationToken)
    {
        using var deliveryLease = await TextEventDeliveryGate.EnterAsync(cancellationToken);
        var previousScope = cursor.LastScopeId;
        IReadOnlyList<PendingTextEventRecord> pending;
        try
        {
            pending = await store.GetDueAsync(timeProvider.GetUtcNow(), BatchSize, cursor, cancellationToken);
        }
        finally
        {
            // Selection may include more scopes than this drain's remaining time permits publishing.
            // Advance round-robin progress only through scopes that are actually attempted.
            cursor.LastScopeId = previousScope;
        }

        var deliveredIds = new List<Guid>(pending.Count);
        var budgetReached = false;
        var retriedDeliveries = 0;
        const int maxParallelScopes = 8;
        var remaining = pending.ToList();
        var running = new Dictionary<Guid, (PendingTextEventRecord Entry, Task<Exception?> Delivery)>();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!budgetReached && remaining.Count > 0)
                {
                    // A stalled network send occupies only its own lane. Keep the database work
                    // sequential and never start a second send for a scope with an outstanding head.
                    var available = maxParallelScopes - running.Count;
                    var entries = remaining.Where(item => !running.ContainsKey(item.Event.ScopeId) &&
                            !cursor.ExcludedScopeIds.Contains(item.Event.ScopeId))
                        .DistinctBy(item => item.Event.ScopeId).Take(available).ToArray();
                    if (entries.Length > 0)
                    {
                        var sends = await PrepareAsync(entries, cancellationToken);
                        for (var i = 0; i < entries.Length; i++)
                        {
                            var entry = entries[i];
                            remaining.Remove(entry);
                            cursor.LastScopeId = entry.Event.ScopeId;
                            running.Add(entry.Event.ScopeId, (entry, TryPublishAsync(sends[i], cancellationToken)));
                            if (timeProvider.GetElapsedTime(startedAt) < DrainTimeBudget) continue;
                            budgetReached = true;
                            break;
                        }
                    }
                }

                if (running.Count == 0) break;
                await Task.WhenAny(running.Values.Select(x => x.Delivery));
                foreach (var (entry, delivery) in running.Values.Where(x => x.Delivery.IsCompleted).ToArray())
                {
                    running.Remove(entry.Event.ScopeId);
                    var failure = await delivery;
                    if (failure is null)
                    {
                        deliveredIds.Add(entry.EventId);
                        if (entry.Attempts > 0) retriedDeliveries++;
                    }
                    else
                    {
                        cursor.ExcludedScopeIds.Add(entry.Event.ScopeId);
                        await RegisterFailureAsync(entry, failure, cancellationToken);
                    }
                }

                budgetReached |= timeProvider.GetElapsedTime(startedAt) >= DrainTimeBudget;
            }
        }
        finally
        {
            // Even cancellation or a failed acknowledgement must not release retention while sends are live.
            if (running.Count > 0) await Task.WhenAll(running.Values.Select(x => x.Delivery));
        }

        var result = new BatchResult(pending.Count, budgetReached);
        if (deliveredIds.Count == 0) return result;

        // A failed acknowledgement leaves the entire published batch available for replay.
        // It is an infrastructure failure, never a failed publication of its last event.
        await store.MarkDeliveredAsync(deliveredIds, cancellationToken);
        if (retriedDeliveries == 0) return result;

        var now = Stopwatch.GetTimestamp();
        var next = Volatile.Read(ref _nextRecoveryLogAt);
        if (now >= next && Interlocked.CompareExchange(ref _nextRecoveryLogAt, now + FailureLogInterval, next) == next &&
            _logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation(
                "Text outbox retry succeeded. Operation={Operation} FailureCode={FailureCode} DeliveredAfterRetry={DeliveredAfterRetry}",
                "TextEventOutboxDelivery", "RetrySucceeded", retriedDeliveries);
        return result;
    }

    private async Task RegisterFailureAsync(PendingTextEventRecord entry, Exception exception, CancellationToken cancellationToken)
    {
        var nextAttempt = timeProvider.GetUtcNow() + RetryDelay(entry.Attempts);
        if (TryBeginFailureLog(entry.Attempts, out var suppressedFailures))
        {
            SafeWorkerFailure.Write(_logger, exception, "TextEventOutboxDelivery",
                failureCode: "TextEventDeliveryFailed",
                context: new SafeWorkerFailureContext
                {
                    EventId = entry.EventId,
                    ScopeId = entry.Event.ScopeId,
                    Attempt = entry.Attempts + 1,
                    RetryAt = nextAttempt,
                    SuppressedFailures = suppressedFailures
                });
        }

        await store.RegisterFailureAsync(entry.EventId, nextAttempt, cancellationToken);
    }

    private async Task<Func<Task>[]> PrepareAsync(IReadOnlyList<PendingTextEventRecord> entries, CancellationToken ct)
    {
        static ChannelEventDto Payload(PendingTextEventRecord entry)
        {
            var payload = ChannelContractMapper.ToContract(entry.Event);
            // A failed send may already have reached the previous active device.
            return entry.Attempts == 0 ? payload : payload with { NotificationTarget = false };
        }

        try
        {
            Dictionary<Guid, ForumMessageMentionsRecord>? edits = null;
            foreach (var entry in entries)
                if (entry.Event.ForumMessageMentions is { } edit)
                    (edits ??= []).Add(entry.Event.EventId, edit);
            return await publisher.PrepareAsync([.. entries.Select(Payload)], edits, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // Isolate a failed projection, admission or routing query before attributing retries.
            if (entries.Count == 1) return [() => Task.FromException(error)];
            var sends = new Func<Task>[entries.Count];
            for (var i = 0; i < entries.Count; i++)
                sends[i] = (await PrepareAsync([entries[i]], ct))[0];
            return sends;
        }
    }

    private static async Task<Exception?> TryPublishAsync(Func<Task> send, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            await send();
            return null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            return error;
        }
    }

    private readonly record struct BatchResult(int Read, bool BudgetReached);

    private static TimeSpan RetryDelay(int attempts)
    {
        var seconds = attempts >= 9 ? MaximumRetryDelay.TotalSeconds : 1 << Math.Max(0, attempts);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaximumRetryDelay.TotalSeconds));
    }

    private static bool TryBeginFailureLog(int attempts, out long suppressedFailures)
    {
        suppressedFailures = 0;
        var attempt = Math.Max(1, attempts + 1);
        if ((attempt & (attempt - 1)) != 0)
        {
            Interlocked.Increment(ref _suppressedFailureCount);
            return false;
        }

        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            var next = Volatile.Read(ref _nextFailureLogAt);
            if (now < next)
            {
                Interlocked.Increment(ref _suppressedFailureCount);
                return false;
            }

            if (Interlocked.CompareExchange(ref _nextFailureLogAt, now + FailureLogInterval, next) != next)
                continue;
            suppressedFailures = Interlocked.Exchange(ref _suppressedFailureCount, 0);
            return true;
        }
    }
}
