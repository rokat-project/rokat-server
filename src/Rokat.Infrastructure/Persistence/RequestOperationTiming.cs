namespace Rokat.Infrastructure.Persistence;

/// <summary>Collects numeric request-local timings across asynchronous DB operations and room waits without retaining SQL or credentials.</summary>
public sealed class RequestOperationTiming : IDisposable
{
    private static readonly AsyncLocal<RequestOperationTiming?> Ambient = new();
    private readonly RequestOperationTiming? _previous;

    private long _commandTicks,
        _connectionTicks,
        _roomWaitTicks,
        _bodyReadTicks,
        _bodyBytes,
        _transactionTicks,
        _transactionOperations;

    private long _commands, _failedCommands, _connections, _maximumCommandTicks;
    public static RequestOperationTiming? Current => Ambient.Value;

    public RequestOperationTiming()
    {
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    public long Commands => Interlocked.Read(ref _commands);
    public long FailedCommands => Interlocked.Read(ref _failedCommands);
    public long Connections => Interlocked.Read(ref _connections);
    public long BodyBytes => Interlocked.Read(ref _bodyBytes);
    public long TransactionOperations => Interlocked.Read(ref _transactionOperations);

    public double TransactionMilliseconds =>
        TimeSpan.FromTicks(Interlocked.Read(ref _transactionTicks)).TotalMilliseconds;

    public double CommandMilliseconds => TimeSpan.FromTicks(Interlocked.Read(ref _commandTicks)).TotalMilliseconds;

    public double MaximumCommandMilliseconds =>
        TimeSpan.FromTicks(Interlocked.Read(ref _maximumCommandTicks)).TotalMilliseconds;

    public double ConnectionMilliseconds =>
        TimeSpan.FromTicks(Interlocked.Read(ref _connectionTicks)).TotalMilliseconds;

    public double RoomWaitMilliseconds => TimeSpan.FromTicks(Interlocked.Read(ref _roomWaitTicks)).TotalMilliseconds;
    public double BodyReadMilliseconds => TimeSpan.FromTicks(Interlocked.Read(ref _bodyReadTicks)).TotalMilliseconds;

    public void Command(TimeSpan duration, bool failed = false)
    {
        Interlocked.Increment(ref _commands);
        if (failed) Interlocked.Increment(ref _failedCommands);
        Interlocked.Add(ref _commandTicks, duration.Ticks);
        long previousMaximum;
        do
        {
            previousMaximum = Interlocked.Read(ref _maximumCommandTicks);
        } while (duration.Ticks > previousMaximum &&
                 Interlocked.CompareExchange(ref _maximumCommandTicks, duration.Ticks, previousMaximum) !=
                 previousMaximum);
    }

    public void Connection(TimeSpan duration)
    {
        Interlocked.Increment(ref _connections);
        Interlocked.Add(ref _connectionTicks, duration.Ticks);
    }

    public void RoomWait(TimeSpan duration)
    {
        Interlocked.Add(ref _roomWaitTicks, duration.Ticks);
    }

    public void Transaction(TimeSpan duration)
    {
        Interlocked.Increment(ref _transactionOperations);
        Interlocked.Add(ref _transactionTicks, duration.Ticks);
    }

    public void BodyRead(TimeSpan duration, int bytes)
    {
        Interlocked.Add(ref _bodyReadTicks, duration.Ticks);
        Interlocked.Add(ref _bodyBytes, bytes);
    }

    public void Dispose()
    {
        Ambient.Value = _previous;
    }
}
