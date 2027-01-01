namespace Rokat.Application.Diagnostics;

/// <summary>Serializes persisted collection preferences with runtime generations and diagnostic snapshot publication.</summary>
public sealed class ServerMetricsCollectionControl(ServerMetricsOptions options)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CollectionState _state = CreateState(options.Enabled, 0);
    private int _initialized;

    public bool Enabled => Volatile.Read(ref _state).Enabled;

    public long? EnabledGeneration
    {
        get
        {
            var state = Volatile.Read(ref _state);
            return state.Enabled ? state.Generation : null;
        }
    }

    public void Initialize(bool? persistedEnabled)
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            throw new InvalidOperationException("Metrics collection has already been initialized.");
        _gate.Wait();
        try
        {
            var previous = ChangeState(persistedEnabled ?? _state.Enabled);
            previous?.Cancel();
            previous?.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(bool enabled, Func<CancellationToken, Task> persist,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(persist);
        CancellationTokenSource? previous;
        Task cancellation;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Once the durable mutation starts, an HTTP disconnect must not separate its commit from runtime application.
            await persist(CancellationToken.None).ConfigureAwait(false);
            previous = ChangeState(enabled);
            cancellation = previous?.CancelAsync() ?? Task.CompletedTask;
        }
        finally
        {
            _gate.Release();
        }

        if (previous is null) return;
        try
        {
            await cancellation.ConfigureAwait(false);
        }
        finally
        {
            previous.Dispose();
        }
    }

    public async Task WaitUntilEnabledAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = Volatile.Read(ref _state);
            if (state.Enabled) return;
            await state.EnabledSignal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ServerMetricsCollectionLease?> BeginCollectionAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = _state;
            return state.Enabled
                ? new ServerMetricsCollectionLease(this, state.Generation,
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, state.Cancellation!.Token))
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendIfCurrentAsync(ServerMetricsCollectionLease lease, IServerMetricsStore store,
        ServerMetricsSnapshot snapshot, DateTimeOffset retainFrom, int maximumSamples,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = _state;
            if (!ReferenceEquals(lease.Owner, this) || lease.IsDisposed || !state.Enabled ||
                state.Generation != lease.Generation || lease.CancellationToken.IsCancellationRequested) return;
            await store.AppendAsync(snapshot, retainFrom, maximumSamples, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private CancellationTokenSource? ChangeState(bool enabled)
    {
        var previous = _state;
        if (previous.Enabled == enabled) return null;
        Volatile.Write(ref _state, CreateState(enabled, checked(previous.Generation + 1)));
        if (enabled) previous.EnabledSignal.TrySetResult();
        return previous.Cancellation;
    }

    private static CollectionState CreateState(bool enabled, long generation)
    {
        var state = new CollectionState(enabled, generation);
        if (enabled) state.EnabledSignal.TrySetResult();
        return state;
    }

    /// <summary>Publishes one immutable enabled state with its own cancellation and asynchronous activation signal.</summary>
    private sealed class CollectionState(bool enabled, long generation)
    {
        public bool Enabled { get; } = enabled;
        public long Generation { get; } = generation;
        public CancellationTokenSource? Cancellation { get; } = enabled ? new CancellationTokenSource() : null;
        public TaskCompletionSource EnabledSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>Owns a cancellable collection generation so a disabled or replaced collector cannot publish late samples.</summary>
public sealed class ServerMetricsCollectionLease : IDisposable
{
    private readonly CancellationTokenSource _cancellation;
    private int _disposed;

    internal ServerMetricsCollectionLease(ServerMetricsCollectionControl owner, long generation,
        CancellationTokenSource cancellation)
    {
        Owner = owner;
        Generation = generation;
        _cancellation = cancellation;
        CancellationToken = cancellation.Token;
    }

    internal ServerMetricsCollectionControl Owner { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public long Generation { get; }
    public CancellationToken CancellationToken { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _cancellation.Dispose();
    }
}
