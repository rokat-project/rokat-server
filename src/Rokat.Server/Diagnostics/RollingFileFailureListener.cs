using Serilog.Core;
using Serilog.Events;

namespace Rokat.Server.Diagnostics;

/// <summary>Reports bounded file sink failures through console and the in-memory log buffer.</summary>
internal sealed class RollingFileFailureListener(Serilog.ILogger logger) : ILoggingFailureListener
{
    private readonly Lock _gate = new();
    private long _lastSignal;

    public void OnLoggingFailed(object sender, LoggingFailureKind kind, string message,
        IReadOnlyCollection<LogEvent>? events, Exception? exception)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (_lastSignal != 0 && now - _lastSignal < TimeSpan.FromMinutes(1).TotalMilliseconds) return;
            _lastSignal = now;
        }

        // Listener details can contain paths, event content, or exception messages.
        logger.Warning("Rolling file logging reported a runtime failure. Operation={Operation} FailureCode={FailureCode} FailureKind={FailureKind}",
            "RollingFileSink", "WriteFailed", kind.ToString());
    }
}
