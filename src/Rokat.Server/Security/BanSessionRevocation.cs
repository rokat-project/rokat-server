using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Server.Diagnostics;
using Serilog.Context;

namespace Rokat.Server.Security;

/// <summary>Repeats the committed realtime and media revocation effects for the exact sessions captured by a ban.</summary>
internal static class BanSessionRevocation
{
    public static async Task RevokeAsync(Guid requestId, BanManagementResult result,
        IRealtimeConnectionRegistry realtime, IMediaSessionStore media)
    {
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await PostCommitModerationDiagnostics.ObserveAsync(
            DisconnectAsync, () => media.RevokeForBanAsync(result.SessionIds, completion.Token));

        return;

        async Task DisconnectAsync()
        {
            if (result is { Replayed: false, SessionIds.Count: > 0 })
                await realtime.NotifyModerationSessionsAsync(result.SessionIds,
                    new MemberModerationNotice(requestId, [MemberModerationNoticeKind.ServerBanned]), CancellationToken.None);
            await Task.WhenAll(result.SessionIds.Select(sessionId =>
                realtime.DisconnectSessionAsync(sessionId, ApiErrorCodes.Banned, completion.Token)));
        }
    }
}

/// <summary>Correlates transport revocation diagnostics with the originating moderation request.</summary>
internal static class PostCommitModerationLogging
{
    public static async Task RunAsync(HttpContext context, string operation, Func<Task> action)
    {
        using var scope = LogContext.PushProperty("RequestId", ApiProblemResults.GetRequestId(context));
        try
        {
            await action();
        }
        catch (Exception exception) when
            (exception.Data[PostCommitModerationDiagnostics.FailedPhasesDataKey] is string phases)
        {
            SafeExceptionLogging.Write(context, exception, operation: operation,
                failureCode: "PostCommitRevocationFailed", levelOverride: LogLevel.Error,
                phase: "PostCommit." + phases);
            throw;
        }
    }
}
