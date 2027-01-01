using System.Diagnostics;

namespace Rokat.Infrastructure.Operations;

/// <summary>Measures the current process's initial setup without persisting timestamps.</summary>
public sealed class ServerSetupTiming
{
    private long _started;
    private readonly SemaphoreSlim _completed = new(0, 1);

    public void Start() => Interlocked.CompareExchange(ref _started, Stopwatch.GetTimestamp(), 0);

    public string DurationClass()
    {
        var started = Volatile.Read(ref _started);
        if (started == 0) return "unknown";
        var elapsed = Stopwatch.GetElapsedTime(started);
        return elapsed.TotalMinutes switch
        {
            < 1 => "lt1",
            < 3 => "1-3",
            < 5 => "3-5",
            _ => "5plus"
        };
    }

    /// <summary>Wakes background publication after setup has committed.</summary>
    public void Complete()
    {
        try { _completed.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Waits for setup completion or the next scheduled publication.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _completed.WaitAsync(timeout, cancellationToken);
}
