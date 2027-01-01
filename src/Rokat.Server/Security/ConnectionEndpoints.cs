using Rokat.Application.Security;
using Rokat.Infrastructure.Security;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Security;

/// <summary>Maps the public user connection and session routes to application services.</summary>
public static class ConnectionEndpoints
{
    public static void MapConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ProtocolConstants.ConnectPath, ConnectAsync);
        endpoints.MapPost(ProtocolConstants.CancelConnectionPath, CancelAsync);
        endpoints.MapPost(ProtocolConstants.LogoutPath, LogoutAsync);
    }

    private static Task<IResult> ConnectAsync(
        HttpContext context, ConnectionService service,
        ConnectionAttemptRegistry attempts, SetupPasswordFileStore setupPasswordFile,
        ILogger<ConnectionService> logger, ApiProtection protection, CancellationToken cancellationToken)
    {
        return RunAttemptAsync<ConnectRequest>(context, attempts,
            static request => (request.RequestId, request.CancellationId), static request => request.Validate(),
            async (request, markIssued, token) =>
            {
                var hardware = HardwareFingerprint.FromContract(request.HardwareFingerprint);
                var result = await service.ConnectAsync(
                    new ConnectCommand(request.InstanceId, request.DisplayName, request.ServerPassword,
                        request.ProfileSecret, hardware, context.Connection.RemoteIpAddress?.ToString(),
                        request.ConnectionLinkCode, request.SelectedPresence is { } presence
                            ? (Rokat.Domain.Security.PresencePreference)(int)presence
                            : null, request.ClientVersion, request.DeviceId, request.DeviceSecret,
                        request.DeviceName, request.ProfileIdentityPublicKey), token);
                markIssued(new ConnectionAttemptRegistry.IssuedSession(result.Session.SessionToken, request.InstanceId,
                    result.ProfileSecret, result.SetupCompleted));
                protection.RememberVerifiedCredential(result.Session.SessionToken, result.Session.UserId,
                    result.Session.SessionId, result.Session.ExpiresAt);
                var response = new ConnectResponse(result.UserId, result.DisplayName, result.ProfileSecret,
                    ToResponse(result.Session), result.SetupRequired, result.DeviceId);
                if (!result.SetupCompleted) return Results.Ok(response);

                try
                {
                    await setupPasswordFile.DeleteAsync(CancellationToken.None);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Initial setup password cleanup will be retried at startup.");
                }

                return Results.Ok(response);
            }, cancellationToken);
    }

    private static async Task<IResult> RunAttemptAsync<TRequest>(HttpContext context,
        ConnectionAttemptRegistry attempts,
        Func<TRequest, (Guid RequestId, Guid CancellationId)> getIds, Action<TRequest> validate,
        Func<TRequest, Action<ConnectionAttemptRegistry.IssuedSession>, CancellationToken, Task<IResult>> issue,
        CancellationToken cancellationToken)
        where TRequest : class
    {
        ConnectionAttemptRegistry.Attempt? attempt = null;
        ConnectionAttemptRegistry.IssuedSession? issued = null;
        CancellationTokenSource? pending = null;
        try
        {
            var request = await context.Request.ReadFromJsonAsync<TRequest>(cancellationToken)
                          ?? throw new ArgumentException("The connection request is required.");
            var (requestId, cancellationId) = getIds(request);
            ApiProblemResults.SetRequestId(context, requestId);
            validate(request);

            attempt = attempts.Begin(cancellationId);
            pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                attempt.Cancellation.Token);
            pending.CancelAfter(TimeSpan.FromSeconds(30));
            pending.Token.ThrowIfCancellationRequested();
            var response = await issue(request, session => issued = session, pending.Token);
            return new ConnectionResponseResult(response, attempts, attempt);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            if (pending?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested &&
                attempt?.Cancellation.IsCancellationRequested == false)
                SafeExceptionLogging.Write(context, exception, operation: "ConnectionAttempt",
                    failureCode: "ConnectionAttemptDeadlineExceeded", levelOverride: LogLevel.Warning);
            return Results.StatusCode(499);
        }
        finally
        {
            pending?.Dispose();
            if (attempt is not null)
            {
                attempts.Complete(attempt, issued);
                if (context.RequestAborted.IsCancellationRequested || attempt.Cancellation.IsCancellationRequested)
                    await attempts.CleanupAsync(attempt);
            }
        }
    }

    private static async Task<IResult> CancelAsync(HttpContext context, ConnectionAttemptRegistry attempts,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<CancelConnectionRequest>(cancellationToken);
        ApiRequestReader.RequireRequestId(context, request?.RequestId ?? Guid.Empty);
        if (request is null || request.CancellationId == Guid.Empty)
            throw new ArgumentException("CancellationId is required.");
        await attempts.CancelAsync(request.CancellationId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext context, SessionService service, CancellationToken cancellationToken)
    {
        try
        {
            var request = await context.Request.ReadFromJsonAsync<LogoutRequest>(cancellationToken);
            ApiRequestReader.RequireRequestId(context, request?.RequestId ?? Guid.Empty);
            await service.LogoutAsync(AccessCredentials.BearerToken(context.Request), cancellationToken);
            return Results.NoContent();
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Logout is intentionally idempotent for malformed, expired and revoked credentials.
            return exception is ConnectionSecurityException
                ? Results.NoContent()
                : ApiProblemResults.From(exception, context);
        }
    }

    private static SessionTokenResponse ToResponse(SessionCredential session)
    {
        return new SessionTokenResponse(session.SessionToken, session.ExpiresAt, session.PasswordVersion,
            session.UserId, session.SessionId);
    }
}
