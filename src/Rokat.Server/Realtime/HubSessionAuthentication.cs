using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Security;
using Rokat.Server.Security;

namespace Rokat.Server.Realtime;

/// <summary>Authenticates a hub session and keeps its verified credential cache current.</summary>
internal static class HubSessionAuthentication
{
    public static async Task<SessionPrincipal> AuthenticateAsync(HubCallerContext context, SessionService sessions,
        ApiProtection protection, string sessionToken)
    {
        try
        {
            var principal = await sessions.AuthenticateAccessAsync(sessionToken, cancellationToken: context.ConnectionAborted,
                ipAddress: context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString());
            protection.RememberVerifiedCredential(sessionToken, principal.UserId, principal.SessionId,
                principal.ExpiresAt);
            return principal;
        }
        catch (ConnectionSecurityException exception)
        {
            protection.ForgetVerifiedCredential(sessionToken);
            throw new HubException($"{exception.Code}: {exception.Message}");
        }
    }
}
