using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Channels;
using Rokat.Application.Moderation;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Bounds command lifetimes and returns safe failures without exposing credentials or message content.</summary>
public sealed class SafeAppHubExceptionFilter(
    ServerActivityMetrics? metrics = null,
    ILogger<SafeAppHubExceptionFilter>? logger = null) : IHubFilter
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);

    private readonly ILogger<SafeAppHubExceptionFilter> _logger =
        logger ?? NullLogger<SafeAppHubExceptionFilter>.Instance;

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var deadlineToken = CancellationToken.None;
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            using var admission = invocationContext.Hub is AppHub hub
                ? hub.AcquireCommandAdmission(invocationContext.HubMethodName)
                : null;
            using var deadline = new CancellationTokenSource(CommandTimeout);
            deadlineToken = deadline.Token;
            // Ordinary invocation cancellation need not stop work on the server.
            // Abort the connection so every existing ConnectionAborted-aware
            // operation unwinds before its hub scope and admission are released.
            await using var abort = deadlineToken.Register(static state => ((HubCallerContext)state!).Abort(),
                invocationContext.Context);
            var result = await next(invocationContext).ConfigureAwait(false);
            if (deadlineToken.IsCancellationRequested)
            {
                metrics?.RecordHub(false, true);
                LogDeadlineExceeded(invocationContext, new TimeoutException(), startedAt);
                return result;
            }

            metrics?.RecordHub(false, false);
            return result;
        }
        catch (OperationCanceledException exception) when (invocationContext.Context.ConnectionAborted
                                                               .IsCancellationRequested)
        {
            metrics?.RecordHub(false, true);
            if (deadlineToken.IsCancellationRequested)
                LogDeadlineExceeded(invocationContext, exception, startedAt);
            throw;
        }
        catch (Exception) when (invocationContext.Context.ConnectionAborted.IsCancellationRequested &&
                                !deadlineToken.IsCancellationRequested)
        {
            metrics?.RecordHub(false, true);
            throw;
        }
        catch (Exception exception)
        {
            metrics?.RecordHub(true, false);
            var requestId = GetRequestId(invocationContext);
            if (deadlineToken.IsCancellationRequested)
                LogDeadlineExceeded(invocationContext, exception, startedAt);
            else if (GetFailureCode(exception) == ApiErrorCodes.InternalError)
                SafeWorkerFailure.Write(_logger, exception,
                    $"{invocationContext.Hub.GetType().Name}.{invocationContext.HubMethodName}",
                    LogLevel.Error,
                    requestId == Guid.Empty ? GetFallbackRequestId(invocationContext) : requestId.ToString("D"),
                    ApiErrorCodes.InternalError);
            throw ToClientException(exception, requestId);
        }
    }

    public static HubException ToClientException(Exception exception, Guid requestId)
    {
        var code = GetFailureCode(exception);
        return new HubException(JsonSerializer.Serialize(new HubCommandFailure(code,
            requestId == Guid.Empty ? null : requestId.ToString("D"),
            code == ApiErrorCodes.RateLimited ? 1 : null,
            (exception as AutoModException)?.PublicExplanation,
            (exception as AutoModException)?.RestrictedUntil,
            (exception as AutoModException)?.CurrentVersion)));
    }

    private static string GetFailureCode(Exception exception)
    {
        var candidate = exception switch
        {
            AutoModException moderation => moderation.Code,
            BotRuleException bot => bot.Code,
            TextChannelException channel => channel.Code,
            ConnectionSecurityException security => security.Code,
            HubException hub => hub.Message.Split(':', 2)[0].Trim(),
            ArgumentException => ApiErrorCodes.InvalidRequest,
            _ => ApiErrorCodes.InternalError
        };
        return ApiErrorCodes.IsKnown(candidate) ? candidate : ApiErrorCodes.InternalError;
    }

    private static Guid GetRequestId(HubInvocationContext invocationContext)
    {
        return invocationContext.HubMethodArguments switch
        {
            [SendMessageRequest request, ..] => request.RequestId,
            [EditMessageRequest request, ..] => request.RequestId,
            [DeleteMessageRequest request, ..] => request.RequestId,
            [SubscribeChannelRequest request, ..] => request.RequestId,
            [UnsubscribeChannelRequest request, ..] => request.RequestId,
            [TypingRequest request, ..] => request.RequestId,
            [HeartbeatRequest request, ..] => request.RequestId,
            [UpdateGameActivityRequest request, ..] => request.RequestId,
            [ReportActivityRequest request, ..] => request.RequestId,
            [_, _, ReactionRequest request] => request.RequestId,
            _ => Guid.Empty
        };
    }

    private void LogDeadlineExceeded(HubInvocationContext invocationContext, Exception exception, long startedAt)
    {
        var requestId = GetRequestId(invocationContext);
        SafeWorkerFailure.Write(_logger, exception,
            $"{invocationContext.Hub.GetType().Name}.{invocationContext.HubMethodName}", LogLevel.Warning,
            requestId == Guid.Empty ? GetFallbackRequestId(invocationContext) : requestId.ToString("D"),
            "CommandDeadlineExceeded",
            new SafeWorkerFailureContext(
                ElapsedMilliseconds: Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                DeadlineMilliseconds: CommandTimeout.TotalMilliseconds));
    }

    private static string? GetFallbackRequestId(HubInvocationContext invocationContext)
    {
        return invocationContext.Context.GetHttpContext()?.TraceIdentifier;
    }
}
