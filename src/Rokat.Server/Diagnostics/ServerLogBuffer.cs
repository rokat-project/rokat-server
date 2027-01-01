using System.Globalization;
using Serilog.Core;
using Serilog.Events;

namespace Rokat.Server.Diagnostics;

/// <summary>Keeps a bounded process-local tail of safe server events for authenticated live diagnostics.</summary>
public sealed class ServerLogBuffer : ILogEventSink
{
    private readonly Lock _gate = new();
    private readonly Queue<AdminLogEntryDto> _entries = new();
    private readonly Guid _streamId = Guid.NewGuid();
    private long _sequence;

    public void Emit(LogEvent logEvent)
    {
        var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
        if (logEvent.Exception is { } error) message += " [" + error.GetType().Name + "]";
        message = message.Replace('\0', ' ');
        if (message.Length > 1024) message = message[..1024] + "…";
        var diagnostic = logEvent.MessageTemplate.Text == SafeRequestLoggingMiddleware.AccessLogTemplate
            ? null
            : ReadDiagnostic(logEvent);
        lock (_gate)
        {
            _entries.Enqueue(new AdminLogEntryDto(++_sequence, logEvent.Timestamp, logEvent.Level.ToString(), message,
                diagnostic));
            while (_entries.Count > 500) _entries.Dequeue();
        }
    }

    private static AdminLogDiagnosticDto? ReadDiagnostic(LogEvent logEvent)
    {
        var operation = ReadSymbol(logEvent, "Operation", 128);
        var failureCode = ReadSymbol(logEvent, "FailureCode", 128);
        var errorType = ReadSymbol(logEvent, "ErrorType", 256);
        if (operation is null && failureCode is null && errorType is null) return null;

        var requestId = ReadProperty(logEvent, "RequestId");
        return new AdminLogDiagnosticDto(operation, failureCode, errorType,
            requestId is not null && IsRequestId(requestId) ? requestId : null);
    }

    private static string? ReadSymbol(LogEvent logEvent, string name, int limit)
    {
        var value = ReadProperty(logEvent, name);
        return value is { Length: > 0 } && value.Length <= limit && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+' or '`') ? value : null;
    }

    private static string? ReadProperty(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var property) && property is ScalarValue { Value: string text }
            ? text : null;

    private static bool IsRequestId(string value) =>
        (value.Length == 36 && Guid.TryParseExact(value, "D", out _)) ||
        (value.Length == 32 && Guid.TryParseExact(value, "N", out _)) ||
        (value.Length == 22 && value[13] == ':' &&
         value[..13].All(character => character is >= '0' and <= '9' or >= 'A' and <= 'V') &&
         value[14..].All(Uri.IsHexDigit));

    public AdminLogsResponse Read(long after, Guid? streamId)
    {
        lock (_gate)
        {
            var reset = (streamId is { } previous && previous != _streamId) || after > _sequence ||
                        (after > 0 && _entries.TryPeek(out var first) && after < first.Sequence - 1);
            var items = (after <= 0 || reset
                ? _entries.TakeLast(100)
                : _entries.Where(entry => entry.Sequence > after).Take(100)).ToArray();
            return new AdminLogsResponse(_streamId, items, items.LastOrDefault()?.Sequence ?? _sequence, reset);
        }
    }
}
