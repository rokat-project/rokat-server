namespace Rokat.Infrastructure.Persistence;

/// <summary>Drains SQLite connections and pauses their admission for exclusive manual maintenance.</summary>
public sealed class DatabaseMaintenanceGate
{
    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _maintenance = new(1, 1);
    private int _connections;
    private bool _paused;
    private TaskCompletionSource _resumed = NewSignal();
    private TaskCompletionSource _drained = NewSignal();

    public async ValueTask<IDisposable> EnterConnectionAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task resumed;
            lock (_sync)
            {
                if (!_paused)
                {
                    if (_connections++ == 0) _drained = NewSignal();
                    return new ConnectionLease(this);
                }

                resumed = _resumed.Task;
            }

            await resumed.WaitAsync(cancellationToken);
        }
    }

    public async ValueTask<IDisposable> EnterMaintenanceAsync(CancellationToken cancellationToken)
    {
        await _maintenance.WaitAsync(cancellationToken);
        try
        {
            Task drained;
            lock (_sync)
            {
                _paused = true;
                _resumed = NewSignal();
                drained = _connections == 0 ? Task.CompletedTask : _drained.Task;
            }

            await drained.WaitAsync(cancellationToken);
            return new Lease(ResumeConnections);
        }
        catch
        {
            ResumeConnections();
            throw;
        }
    }

    private void ReleaseConnection()
    {
        lock (_sync)
        {
            if (--_connections == 0) _drained.TrySetResult();
        }
    }

    private void ResumeConnections()
    {
        lock (_sync)
        {
            _paused = false;
            _resumed.TrySetResult();
        }

        _maintenance.Release();
    }

    private static TaskCompletionSource NewSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Releases an admitted connection exactly once.</summary>
    private sealed class ConnectionLease(DatabaseMaintenanceGate owner) : IDisposable
    {
        private DatabaseMaintenanceGate? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseConnection();
    }

    /// <summary>Releases an admission once, including exception and cancellation paths.</summary>
    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
