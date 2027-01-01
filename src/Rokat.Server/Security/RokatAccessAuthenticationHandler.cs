using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Rokat.Application.Bots;
using Rokat.Application.Security;

namespace Rokat.Server.Security;

/// <summary>Authenticates human and machine sessions while preserving their distinct actor identities.</summary>
public sealed class RokatAccessAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public new const string Scheme = "RokatAccess";

    internal static SessionPrincipal RequirePrincipal(HttpContext context)
    {
        return context.Items.TryGetValue(typeof(SessionPrincipal), out var principal) &&
               principal is SessionPrincipal session
            ? session
            : throw new ConnectionSecurityException("Authentication is required.", ApiErrorCodes.Forbidden);
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = AccessCredentials.BearerToken(Request);
        if (string.IsNullOrWhiteSpace(token)) return AuthenticateResult.NoResult();
        try
        {
            SessionPrincipal principal;
            var sessions = Context.RequestServices.GetRequiredService<SessionService>();
            if (token.StartsWith("bot_", StringComparison.Ordinal) && token.Length >= 38 && token[36] == '_' &&
                Guid.TryParseExact(token.AsSpan(4, 32), "N", out _))
            {
                var bot = await Context.RequestServices.GetRequiredService<IBotAccessStore>()
                    .AuthenticateAsync(token, Context.RequestAborted);
                Context.Items[typeof(BotPrincipal)] = bot;
                principal = bot.ToSessionPrincipal();
            }
            else
            {
                principal = await sessions.AuthenticateAccessAsync(token, cancellationToken: Context.RequestAborted,
                    ipAddress: Context.Connection.RemoteIpAddress?.ToString());
            }

            if (principal.IsBot)
                await sessions.EnsureServerSetupAccessAsync(principal.UserId, Context.RequestAborted);

            Context.RequestServices.GetRequiredService<ApiProtection>()
                .RememberVerifiedCredential(token, principal.BotInstallationId ?? principal.UserId,
                    principal.SessionId, principal.ExpiresAt);
            var identity = new ClaimsIdentity(Scheme);
            identity.AddClaim(new Claim(AccessCredentials.UserIdClaim, principal.UserId.ToString("D")));
            identity.AddClaim(new Claim(AccessCredentials.SessionIdClaim, principal.SessionId.ToString("D")));
            identity.AddClaim(new Claim(AccessCredentials.ActorKindClaim, principal.IsBot ? "bot" : "human"));
            identity.AddClaim(new Claim(AccessCredentials.PasswordVersionClaim,
                principal.PasswordVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Context.Items[typeof(SessionPrincipal)] = principal;
            var properties = new AuthenticationProperties();
            if (principal is { IsBot: false, ExpiresAt: { } expiresAt }) properties.ExpiresUtc = expiresAt;
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity),
                properties, Scheme));
        }
        catch (ConnectionSecurityException exception)
        {
            Context.RequestServices.GetRequiredService<ApiProtection>().ForgetVerifiedCredential(token);
            return AuthenticateResult.Fail(exception);
        }
        catch (Rokat.Application.Channels.TextChannelException exception)
        {
            Context.RequestServices.GetRequiredService<ApiProtection>().ForgetVerifiedCredential(token);
            return AuthenticateResult.Fail(exception);
        }
        catch (Rokat.Domain.Bots.BotRuleException exception)
        {
            Context.RequestServices.GetRequiredService<ApiProtection>().ForgetVerifiedCredential(token);
            return AuthenticateResult.Fail(
                new ConnectionSecurityException("Bot authentication failed.", exception.Code));
        }
    }
}
