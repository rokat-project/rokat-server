using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Rokat.Application.Security;

namespace Rokat.Server.Security;

/// <summary>Checks profile bearer sessions against current administration subsection permissions.</summary>
public sealed class RokatAdminAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public new const string Scheme = "RokatAdmin";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = AccessCredentials.BearerToken(Request);
        if (string.IsNullOrWhiteSpace(token))
            return AuthenticateResult.NoResult();

        try
        {
            var administration = Context.RequestServices.GetRequiredService<AdministrationService>();
            var principal = await AdministrationRequestAuthorization.RequireCurrentAsync(Context, administration,
                token, Context.RequestAborted);
            Context.RequestServices.GetRequiredService<ApiProtection>()
                .RememberVerifiedCredential(token, principal.UserId, principal.SessionId);
            var identity = new ClaimsIdentity(Scheme);
            identity.AddClaim(new Claim(AccessCredentials.SessionIdClaim, principal.SessionId.ToString("D")));
            identity.AddClaim(new Claim(AccessCredentials.UserIdClaim, principal.UserId.ToString("D")));
            Context.Items[typeof(AdministrationPrincipal)] = principal;
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme));
        }
        catch (ConnectionSecurityException exception)
        {
            Context.RequestServices.GetRequiredService<ApiProtection>().ForgetVerifiedCredential(token);
            return AuthenticateResult.Fail(exception);
        }
    }
}
