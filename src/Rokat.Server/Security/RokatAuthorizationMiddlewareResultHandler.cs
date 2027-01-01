using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Rokat.Application.Security;

namespace Rokat.Server.Security;

/// <summary>Preserves Rokat problem-details codes for authorization challenges and forbids.</summary>
public sealed class RokatAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _fallback = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged)
        {
            // PolicyEvaluator drops failed authentication results when no scheme succeeds.
            // Retrieve each handler's cached result so bans and revocations remain terminal failures.
            ConnectionSecurityException? authenticationFailure = null;
            foreach (var scheme in policy.AuthenticationSchemes)
            {
                var authentication = await context.AuthenticateAsync(scheme);
                if (authentication.Failure is not ConnectionSecurityException failure) continue;

                authenticationFailure = failure;
                break;
            }

            var hasCredential = !string.IsNullOrWhiteSpace(AccessCredentials.BearerToken(context.Request));
            var exception = authenticationFailure ?? (hasCredential
                ? new ConnectionSecurityException("The session credential is expired or invalid.",
                    ApiErrorCodes.SessionExpired)
                : new ConnectionSecurityException("Authentication is required.", ApiErrorCodes.Forbidden));
            await ApiProblemResults.From(exception, context).ExecuteAsync(context);
            return;
        }

        if (authorizeResult.Forbidden)
        {
            await ApiProblemResults.From(new ConnectionSecurityException("The requested operation is not allowed.",
                ApiErrorCodes.Forbidden), context).ExecuteAsync(context);
            return;
        }

        await _fallback.HandleAsync(next, context, policy, authorizeResult);
    }
}
