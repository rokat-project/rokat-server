using System.Diagnostics;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Security;
using Serilog;
using Serilog.Context;
using Serilog.Events;

namespace Rokat.Server.Diagnostics;

/// <summary>Counts completed requests and emits correlated access events without raw exception or transport data.</summary>
public sealed class SafeRequestLoggingMiddleware(RequestDelegate next, ServerActivityMetrics? metrics = null)
{
    internal const string AccessLogTemplate =
        "HTTP {RequestMethod} {RequestRoute} returned {StatusCode} in {Elapsed:0.0} ms. Outcome={Outcome} " +
        "Slow={Slow} SlowDatabase={SlowDatabase} ResponseStartMs={ResponseStartMs:0.0} DbOpenCount={DbOpenCount} DbOpenMs={DbOpenMs:0.0} " +
        "SqlCount={SqlCount} SqlExecuteMs={SqlExecuteMs:0.0} SqlMaxMs={SqlMaxMs:0.0} SqlFailed={SqlFailed} " +
        "DbTransactionOps={DbTransactionOps} DbTransactionMs={DbTransactionMs:0.0} " +
        "RoomWaitMs={RoomWaitMs:0.0} BodyReadMs={BodyReadMs:0.0} BodyBytes={BodyBytes} " +
        "GcPauseMs={GcPauseMs:0.0} ThreadPoolQueue={ThreadPoolQueue}";

    public async Task InvokeAsync(HttpContext context)
    {
        // Correlation headers are untrusted diagnostic hints and never authorize an operation.
        if (Guid.TryParse(context.Request.Headers["X-Request-Id"], out var suppliedRequestId))
            ApiProblemResults.SetRequestId(context, suppliedRequestId);
        if (Guid.TryParse(context.Request.Headers["X-Operation-Id"], out var suppliedOperationId))
            ApiProblemResults.SetOperationId(context, suppliedOperationId);
        var started = Stopwatch.GetTimestamp();
        var gcPauseAtStart = GC.GetTotalPauseDuration();
        using var timing = new RequestOperationTiming();
        var requestBody = context.Request.Body;
        if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            context.Request.Body = new RequestBodyTimingStream(requestBody, timing);
        double? responseStartMilliseconds = null;
        Exception? failure = null;
        using var requestScope = LogContext.PushProperty("RequestId", ApiProblemResults.GetRequestId(context));
        context.Response.OnStarting(() =>
        {
            responseStartMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            context.Response.Headers["X-Request-Id"] = ApiProblemResults.GetRequestId(context);
            context.Response.Headers["X-Trace-Id"] = context.TraceIdentifier;
            if (ApiProblemResults.GetOperationId(context) is { } operationId)
                context.Response.Headers["X-Operation-Id"] = operationId;
            return Task.CompletedTask;
        });
        try
        {
            await next(context);
        }
        catch (Exception exception)
        {
            failure = exception;
            if (!(context.RequestAborted.IsCancellationRequested &&
                  exception is OperationCanceledException or IOException))
                SafeExceptionLogging.Write(context, exception);
            throw;
        }
        finally
        {
            context.Request.Body = requestBody;
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var aborted = context.RequestAborted.IsCancellationRequested;
            var status = failure is not null && !aborted
                ? StatusCodes.Status500InternalServerError
                : context.Response.StatusCode;
            // Long-lived hubs, media sockets and diagnostics polling must not distort application throughput or latency.
            var path = context.Request.Path;
            var metricsRequest = path.StartsWithSegments("/api/v1/admin/metrics", StringComparison.OrdinalIgnoreCase);
            if (!path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase) && !metricsRequest &&
                !RokatRouteSecurity.IsUpgradedMediaSocket(context))
                metrics?.RecordHttp(elapsed, status, aborted);

            var binaryUpload = HttpMethods.IsPatch(context.Request.Method) &&
                               context.Request.Path.StartsWithSegments("/api/v1/files/tus");
            var slowDatabase =
                timing.ConnectionMilliseconds + timing.CommandMilliseconds + timing.TransactionMilliseconds >= 200;
            var slow = ((elapsed >= 200 && !binaryUpload) || slowDatabase) &&
                       context.Request.Path.StartsWithSegments("/api/v1") &&
                       !metricsRequest;
            var routineSuccess = status < 400 && !slow &&
                                 (metricsRequest || path == "/api/v1/admin/logs" || path == "/health/live" ||
                                  path == "/health/ready" || path.StartsWithSegments("/hubs/v1/bots"));
            // A cancelled client does not make a fifteen-second DB/room wait uninteresting.
            // Keep fast disconnects quiet, but retain phase timings for slow aborted API work.
            var level = status == StatusCodes.Status429TooManyRequests
                ? LogEventLevel.Debug
                : status >= 500 && !aborted
                    ? LogEventLevel.Error
                    : slow
                        ? LogEventLevel.Warning
                        : aborted || routineSuccess
                            ? LogEventLevel.Debug
                            : LogEventLevel.Information;
            if (Log.IsEnabled(level))
            {
                var logger = Log.ForContext<SafeRequestLoggingMiddleware>()
                    .ForContext("OperationId", ApiProblemResults.GetOperationId(context))
                    .ForContext("RequestId", ApiProblemResults.GetRequestId(context));
                if (status >= 400 || slow)
                    logger = logger.ForContext("TransportRequestId", context.TraceIdentifier);
                logger.Write(level, AccessLogTemplate,
                    SafeRequestLogging.Method(context), SafeRequestLogging.Route(context), status, elapsed,
                    aborted ? "Aborted" : "Completed", slow, slowDatabase, responseStartMilliseconds,
                    timing.Connections,
                    timing.ConnectionMilliseconds,
                    timing.Commands, timing.CommandMilliseconds, timing.MaximumCommandMilliseconds,
                    timing.FailedCommands,
                    timing.TransactionOperations, timing.TransactionMilliseconds,
                    timing.RoomWaitMilliseconds, timing.BodyReadMilliseconds, timing.BodyBytes,
                    (GC.GetTotalPauseDuration() - gcPauseAtStart).TotalMilliseconds, ThreadPool.PendingWorkItemCount);
            }
        }
    }
}
