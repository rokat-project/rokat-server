namespace Rokat.Server.Bots;

/// <summary>Allows one unacknowledged delivery per socket, independently of durable business completion.</summary>
public sealed class BotUpdateStream
{
    private readonly Lock _gate = new();
    private Guid _delivery;
    private TaskCompletionSource _acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Guid Prepare()
    {
        lock (_gate)
        {
            _delivery = Guid.NewGuid();
            _acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _delivery;
        }
    }

    public bool Acknowledge(Guid delivery)
    {
        lock (_gate)
        {
            if (delivery == Guid.Empty || delivery != _delivery) return false;
            _acknowledged.TrySetResult();
            return true;
        }
    }

    public Task WaitAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return _acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _acknowledged.TrySetCanceled();
        }
    }
}
