using Rokat.Application.Security;

namespace Rokat.Server.Security;

/// <summary>Bounds pending connection attempts and compensates cancellation before or after credential delivery.</summary>
internal sealed class ConnectionAttemptRegistry(
    IServiceScopeFactory scopes,
    ILogger<ConnectionAttemptRegistry> logger,
    TimeProvider? timeProvider = null)
    : BackgroundService
{
    private const int MaximumAttempts = 4096;
    private const int MaximumCancellationTombstones = 1024;
    private const int MaximumFailedAttemptIds = 4096;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(2);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Attempt> _attempts = [];
    private readonly PriorityQueue<(Guid Id, Attempt Attempt), DateTimeOffset> _expiry = new();
    private readonly Dictionary<Guid, DateTimeOffset> _failedAttemptIds = [];
    private readonly Queue<(Guid Id, DateTimeOffset ExpiresAt)> _failedAttemptExpiry = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private int _startedCount;
    private int _cancellationCount;

    public Attempt Begin(Guid cancellationId)
    {
        lock (_gate)
        {
            Validate(cancellationId);
            RemoveExpired();
            if (_failedAttemptIds.ContainsKey(cancellationId) ||
                _attempts.TryGetValue(cancellationId, out var attempt) && attempt.Started)
                throw new ArgumentException("The connection attempt has already been used.");
            if (_startedCount >= MaximumAttempts) throw new ConnectionAttemptLimitException();
            if (attempt is null) return Add(cancellationId, true);
            _cancellationCount--;
            _startedCount++;
            attempt.Started = true;
            CompactExpiryQueueIfNeeded();
            return attempt;
        }
    }

    public void Complete(Attempt attempt, IssuedSession? session)
    {
        lock (_gate)
        {
            attempt.ExpiresAt = _clock.GetUtcNow() + Retention;
            attempt.Completion.TrySetResult(session);
            if (session is null)
            {
                if (_attempts.TryGetValue(attempt.Id, out var current) && ReferenceEquals(current, attempt))
                {
                    _attempts.Remove(attempt.Id);
                    _startedCount--;
                }

                // Failed attempts retain duplicate protection briefly without consuming the capacity
                // reserved for issued sessions or pre-request cancellation tombstones.
                RememberFailedAttempt(attempt.Id, attempt.ExpiresAt);
                attempt.Cancellation.Dispose();
                CompactExpiryQueueIfNeeded();
                return;
            }

            _expiry.Enqueue((attempt.Id, attempt), attempt.ExpiresAt);
        }
    }

    public async Task CancelAsync(Guid cancellationId, CancellationToken cancellationToken)
    {
        Attempt attempt;
        bool started;
        lock (_gate)
        {
            Validate(cancellationId);
            RemoveExpired();
            if (_failedAttemptIds.ContainsKey(cancellationId)) return;
            if (!_attempts.TryGetValue(cancellationId, out attempt!))
            {
                if (_cancellationCount >= MaximumCancellationTombstones) throw new ConnectionAttemptLimitException();
                attempt = Add(cancellationId, false);
            }

            attempt.Cancellation.Cancel();
            started = attempt.Started;
        }

        // A tombstone also rejects an original request that arrives after its cancellation.
        if (!started) return;
        await attempt.Completion.Task.WaitAsync(cancellationToken);
        await CleanupAsync(attempt);
    }

    public async Task CleanupAsync(Attempt attempt)
    {
        attempt.NeedsCleanup = true;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = false;
        try
        {
            await attempt.CleanupGate.WaitAsync(cleanup.Token);
            entered = true;
            if (attempt.Cleaned || !attempt.Completion.Task.IsCompletedSuccessfully) return;
            var session = await attempt.Completion.Task;
            if (session is null)
            {
                attempt.Cleaned = true;
                return;
            }

            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SessionService>()
                .LogoutAsync(session.AccessToken, cleanup.Token);
            if (session is { PreserveProfile: false, ProfileSecret: { Length: > 0 } secret })
                await scope.ServiceProvider.GetRequiredService<ProfileRemovalService>()
                    .RemoveAsync(session.InstanceId, secret, cleanup.Token);
            attempt.Cleaned = true;
        }
        catch (Exception)
        {
            logger.LogWarning("Cancelled connection cleanup could not complete.");
        }
        finally
        {
            if (entered) attempt.CleanupGate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Attempt[] pending;
                lock (_gate)
                {
                    pending = [.. _attempts.Values.Where(attempt => attempt is
                        { NeedsCleanup: true, Cleaned: false, Completion.Task.IsCompletedSuccessfully: true })];
                }

                foreach (var attempt in pending)
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    await CleanupAsync(attempt);
                }

                lock (_gate)
                {
                    RemoveExpired();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private Attempt Add(Guid cancellationId, bool started)
    {
        var attempt = new Attempt(cancellationId) { ExpiresAt = _clock.GetUtcNow() + Retention, Started = started };
        _attempts.Add(cancellationId, attempt);
        if (!started) _expiry.Enqueue((cancellationId, attempt), attempt.ExpiresAt);
        if (started) _startedCount++;
        else _cancellationCount++;
        return attempt;
    }

    private static void Validate(Guid cancellationId)
    {
        if (cancellationId == Guid.Empty) throw new ArgumentException("CancellationId is required.");
    }

    private void RemoveExpired()
    {
        var now = _clock.GetUtcNow();
        while (_expiry.TryPeek(out _, out var due) && due <= now)
        {
            var (id, expired) = _expiry.Dequeue();
            if (!_attempts.TryGetValue(id, out var current) || !ReferenceEquals(current, expired) ||
                expired.ExpiresAt > now) continue;
            if (expired is { NeedsCleanup: true, Cleaned: false } or
                { Started: true, Completion.Task.IsCompleted: false })
            {
                _expiry.Enqueue((id, expired), now.AddSeconds(10));
                continue;
            }

            _attempts.Remove(id);
            if (expired.Started) _startedCount--;
            else _cancellationCount--;
            expired.Cancellation.Dispose();
        }

        while (_failedAttemptExpiry.TryPeek(out var failed) && failed.ExpiresAt <= now)
        {
            _failedAttemptExpiry.Dequeue();
            if (_failedAttemptIds.TryGetValue(failed.Id, out var expiresAt) && expiresAt == failed.ExpiresAt)
                _failedAttemptIds.Remove(failed.Id);
        }

        CompactExpiryQueueIfNeeded();
    }

    private void RememberFailedAttempt(Guid id, DateTimeOffset expiresAt)
    {
        while (_failedAttemptExpiry.Count >= MaximumFailedAttemptIds)
        {
            var oldest = _failedAttemptExpiry.Dequeue();
            if (_failedAttemptIds.TryGetValue(oldest.Id, out var current) && current == oldest.ExpiresAt)
                _failedAttemptIds.Remove(oldest.Id);
        }

        _failedAttemptIds[id] = expiresAt;
        _failedAttemptExpiry.Enqueue((id, expiresAt));
    }

    private void CompactExpiryQueueIfNeeded()
    {
        // PriorityQueue has no arbitrary removal; compact lazy entries so repeated tombstone reuse
        // cannot grow the queue beyond a fixed multiple of the live registry size.
        if (_expiry.Count <= _attempts.Count * 2 + MaximumCancellationTombstones) return;
        _expiry.Clear();
        foreach (var attempt in _attempts.Values.Where(HasExpiry))
            _expiry.Enqueue((attempt.Id, attempt), attempt.ExpiresAt);
    }

    private static bool HasExpiry(Attempt attempt)
    {
        if (!attempt.Started) return true;
        var task = attempt.Completion.Task;
        if (!task.IsCompletedSuccessfully) return false;
        return task.Result is not null;
    }

    public override void Dispose()
    {
        base.Dispose();
        lock (_gate)
        {
            foreach (var attempt in _attempts.Values) attempt.Cancellation.Dispose();
            _attempts.Clear();
            _expiry.Clear();
            _failedAttemptIds.Clear();
            _failedAttemptExpiry.Clear();
            _startedCount = 0;
            _cancellationCount = 0;
        }
    }

    /// <summary>Keeps one unguessable cancellation capability and its eventual session until the delivery window expires.</summary>
    internal sealed class Attempt(Guid id)
    {
        public Guid Id { get; } = id;
        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource<IssuedSession?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SemaphoreSlim CleanupGate { get; } = new(1, 1);
        public bool Started { get; set; }
        public volatile bool Cleaned;
        public volatile bool NeedsCleanup;
        public DateTimeOffset ExpiresAt { get; set; }
    }

    internal sealed record IssuedSession(
        string AccessToken,
        Guid InstanceId = default,
        string? ProfileSecret = null,
        bool PreserveProfile = false);
}

/// <summary>Reports exhausted connection capacity without treating expected backpressure as a server failure.</summary>
internal sealed class ConnectionAttemptLimitException : Exception;
