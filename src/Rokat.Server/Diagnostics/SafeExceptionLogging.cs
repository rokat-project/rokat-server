using System.Data.Common;
using System.Diagnostics;
using MySqlConnector;
using Rokat.Server.Security;

namespace Rokat.Server.Diagnostics;

/// <summary>Records bounded exception types and method-only stacks without messages, payloads, source paths or secrets.</summary>
public static class SafeExceptionLogging
{
    private static readonly object LoggedExceptionKey = new();
    private const int MaximumCauses = 6;
    private const int MaximumFrames = 48;

    private const string MessageTemplate =
        "Server request failure. RequestId={RequestId} TransportRequestId={TransportRequestId} Operation={Operation} FailureCode={FailureCode} Phase={Phase} ProviderCode={ProviderCode} OperationElapsedMs={OperationElapsedMs} Route={RequestRoute} RequestAborted={RequestAborted} " +
        "ErrorType={ErrorType} InnerErrorTypes={InnerErrorTypes} HResults={HResults} ProviderCodes={ProviderCodes} SafeStack={SafeStack}";

    public static void Write(HttpContext context, Exception exception,
        ILogger? logger = null, string operation = "HttpRequest", string? failureCode = null,
        LogLevel? levelOverride = null, string? phase = null, int? providerCode = null,
        double? operationElapsedMs = null)
    {
        if (context.Items.TryGetValue(LoggedExceptionKey, out var previous) &&
            ReferenceEquals(previous, exception)) return;
        context.Items[LoggedExceptionKey] = exception;
        var expectedReadAbort = context.RequestAborted.IsCancellationRequested &&
                                exception is MySqlException or ObjectDisposedException or IOException
                                    or OperationCanceledException;
        var level = levelOverride ?? (expectedReadAbort ? LogLevel.Debug : LogLevel.Error);
        var serilogLevel = level switch
        {
            LogLevel.Trace => Serilog.Events.LogEventLevel.Verbose,
            LogLevel.Debug => Serilog.Events.LogEventLevel.Debug,
            LogLevel.Information => Serilog.Events.LogEventLevel.Information,
            LogLevel.Warning => Serilog.Events.LogEventLevel.Warning,
            LogLevel.Critical => Serilog.Events.LogEventLevel.Fatal,
            _ => Serilog.Events.LogEventLevel.Error
        };
        var serilog = logger is null
            ? Serilog.Log.ForContext("SourceContext", typeof(SafeExceptionLogging).FullName)
            : null;
        if (logger is not null && !logger.IsEnabled(level)) return;
        if (logger is null && serilog?.IsEnabled(serilogLevel) != true) return;

        var errorTypes = new List<string>();
        var errorCodes = new List<string>();
        var providerCodes = new List<string>();
        var frames = new List<string>();
        var cause = exception;
        for (var depth = 0; cause is not null && depth < MaximumCauses; depth++, cause = cause.InnerException)
        {
            errorTypes.Add(Symbol(cause.GetType().FullName ?? cause.GetType().Name));
            errorCodes.Add($"0x{cause.HResult:X8}");
            if (cause is DbException databaseFailure)
            {
                providerCodes.Add($"{depth}:ErrorCode={databaseFailure.ErrorCode}");
                if (databaseFailure.SqlState is { Length: 5 } state &&
                    state.All(character => character is >= 'A' and <= 'Z' or >= '0' and <= '9'))
                    providerCodes.Add($"{depth}:SqlState={state}");
            }

            if (cause is MySqlException mariaDbFailure)
                providerCodes.Add($"{depth}:MariaDbStatus={mariaDbFailure.Number}");
            // File information and Exception.StackTrace/ToString can expose local paths or exception messages.
            var stack = new StackTrace(cause, false);
            for (var index = 0; index < stack.FrameCount && index < 16 && frames.Count < MaximumFrames; index++)
            {
                var method = stack.GetFrame(index)?.GetMethod();
                if (method is null) continue;
                frames.Add($"{depth}:{Symbol(method.DeclaringType?.FullName ?? "Unknown")}.{Symbol(method.Name)}");
            }
        }

        var requestId = ApiProblemResults.GetRequestId(context);
        var innerTypes = errorTypes.Skip(1).ToArray();
        var safeFailureCode = failureCode is null ? "RequestFailure" : Symbol(failureCode);
        var safePhase = phase is null ? null : Symbol(phase);
        if (logger is not null)
            logger.Log(level,
                MessageTemplate, requestId, context.TraceIdentifier, operation, safeFailureCode,
                safePhase, providerCode, operationElapsedMs, SafeRequestLogging.Route(context),
                context.RequestAborted.IsCancellationRequested, errorTypes[0], innerTypes, errorCodes.ToArray(),
                providerCodes.ToArray(), frames.ToArray());
        else
            serilog?.Write(
                serilogLevel,
                MessageTemplate,
                requestId, context.TraceIdentifier, operation, safeFailureCode, safePhase, providerCode, operationElapsedMs,
                SafeRequestLogging.Route(context),
                context.RequestAborted.IsCancellationRequested,
                errorTypes[0], innerTypes,
                errorCodes.ToArray(), providerCodes.ToArray(), frames.ToArray());
    }

    private static string Symbol(string value)
    {
        return new string(value.Take(256)
            .Where(character => char.IsLetterOrDigit(character) || "._+`<>".Contains(character)).ToArray());
    }
}
