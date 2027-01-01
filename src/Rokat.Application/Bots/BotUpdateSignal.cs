namespace Rokat.Application.Bots;

/// <summary>Wakes live bot streams after committed changes without retaining payloads or polling storage.</summary>
public sealed class BotUpdateSignal
{
    private readonly Lock _gate = new();
    private long _revision;
    private TaskCompletionSource _changed = NewCompletion();

    public long Revision
    {
        get
        {
            lock (_gate)
            {
                return _revision;
            }
        }
    }

    public void Notify()
    {
        TaskCompletionSource previous;
        lock (_gate)
        {
            _revision++;
            previous = _changed;
            _changed = NewCompletion();
        }

        previous.TrySetResult();
    }

    public Task WaitAsync(long revision, CancellationToken ct)
    {
        lock (_gate)
        {
            return revision != _revision ? Task.CompletedTask : _changed.Task.WaitAsync(ct);
        }
    }

    private static TaskCompletionSource NewCompletion()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
