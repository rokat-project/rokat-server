using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Rokat.Application.Security;

namespace Rokat.Server.Security;

/// <summary>Applies the user or administrator authentication scheme to mixed protocol endpoint groups.</summary>
public sealed class RokatRouteAuthorizationFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        var path = RokatRouteSecurity.Path(httpContext);
        if (httpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null ||
            !RokatRouteSecurity.IsApplicationRoute(path) || RokatRouteSecurity.IsPublic(path))
            return await next(context);

        var result = await httpContext.AuthenticateAsync(RokatRouteSecurity.AuthenticationScheme(path));
        if (!result.Succeeded)
        {
            var exception = result.Failure as ConnectionSecurityException
                            ?? new ConnectionSecurityException("Authentication is required.", ApiErrorCodes.Forbidden);
            return ApiProblemResults.From(exception, httpContext);
        }

        httpContext.User = result.Principal!;
        return await next(context);
    }
}
