using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Bots;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Server.Diagnostics;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Provides only granted bot event subscriptions, recovery boundaries and short application leases.</summary>
public sealed partial class BotHub(
    IBotAccessStore access,
    BotRuntimeConnections connections,
    ApiProtection protection,
    TimeProvider clock,
    IServiceProvider services,
    IServiceScopeFactory scopes,
    BotUpdateSignal updates,
    ILogger<BotHub>? logger = null) : Hub
{
    private readonly ILogger<BotHub> _logger = logger ?? NullLogger<BotHub>.Instance;

    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        var token = http is null ? null : AccessCredentials.BearerToken(http.Request);
        if (string.IsNullOrWhiteSpace(token)) throw Failure("BotCredentialsInvalid");
        BotPrincipal principal;
        try
        {
            principal = await access.AuthenticateAsync(token, Context.ConnectionAborted);
        }
        catch (Exception exception)
        {
            SafeHubHandshakeLogging.Write(_logger, Context, nameof(BotHub), exception);
            throw;
        }

        if (!protection.TryConsume("bot.hub-handshake", principal.InstallationId.ToString("D"), 240, 60))
            throw Failure("RateLimited");
        try
        {
            connections.Register(Context.ConnectionId, principal, token, Context.Abort);
        }
        catch (InvalidOperationException)
        {
            throw Failure("RateLimited");
        }

        try
        {
            await access.RecordActivityAsync(principal, Context.ConnectionAborted);
            await base.OnConnectedAsync();
        }
        catch (Exception exception)
        {
            SafeHubHandshakeLogging.Write(_logger, Context, nameof(BotHub), exception);
            connections.Remove(Context.ConnectionId);
            throw;
        }
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public async Task<BotHeartbeatDto> Heartbeat(BotHeartbeatRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelIds is null ||
            request.ChannelIds.Count != 0)
            throw Failure("InvalidRequest");
        Guid? installationId = null;
        try
        {
            var (principal, _) = await RequireAsync();
            installationId = principal.InstallationId;
            connections.Touch(Context.ConnectionId);
            await access.RecordActivityAsync(principal, Context.ConnectionAborted);
            var now = clock.GetUtcNow();
            return new BotHeartbeatDto(now, now.Add(BotRuntimeConnections.Lease), []);
        }
        catch (OperationCanceledException) when (Context.ConnectionAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not HubException and not ConnectionSecurityException
                                              and not BotRuleException and not OutOfMemoryException)
        {
            installationId ??= connections.Get(Context.ConnectionId)?.Principal.InstallationId;
            SafeWorkerFailure.Write(_logger, exception, "BotHub.Heartbeat", LogLevel.Warning,
                request.RequestId.ToString("D"), "HeartbeatFailed",
                new SafeWorkerFailureContext { InstallationId = installationId });
            throw;
        }
    }

    public async Task RenewAuthentication(BotRenewAuthenticationRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.AccessToken))
            throw Failure("InvalidRequest");
        var existing = connections.Get(Context.ConnectionId) ?? throw Failure("BotCredentialsInvalid");
        if (!protection.TryConsume("bot.hub-renew", existing.Principal.InstallationId.ToString("D"), 20, 2))
            throw Failure("RateLimited");
        var principal = await access.AuthenticateAsync(request.AccessToken, Context.ConnectionAborted);
        if (principal != existing.Principal) throw Failure("Forbidden");
        connections.Renew(Context.ConnectionId, principal, request.AccessToken);
        await access.RecordActivityAsync(principal, Context.ConnectionAborted);
    }

    private async Task<(BotPrincipal Principal, BotAccessContext Current)> RequireAsync()
    {
        var state = connections.Get(Context.ConnectionId) ?? throw Failure("BotCredentialsInvalid");
        if (!protection.TryConsume("bot.hub-commands", state.Principal.InstallationId.ToString("D"), 120, 20))
            throw Failure("RateLimited");
        if (state.ExpiresAt <= clock.GetUtcNow())
        {
            connections.Terminate(Context.ConnectionId, state.Token);
            throw Failure("SessionExpired");
        }

        try
        {
            var principal = await access.AuthenticateAsync(state.Token, Context.ConnectionAborted);
            return principal != state.Principal
                ? throw Failure("BotCredentialsInvalid")
                : (principal, await access.RequireCurrentAsync(principal, Context.ConnectionAborted));
        }
        catch (ConnectionSecurityException)
        {
            connections.Terminate(Context.ConnectionId, state.Token);
            throw Failure("BotCredentialsInvalid");
        }
    }

    private static HubException Failure(string code)
    {
        return new HubException($"{code}: The bot operation was refused.");
    }
}
