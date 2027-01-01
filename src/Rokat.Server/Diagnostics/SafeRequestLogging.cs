using Microsoft.AspNetCore.Diagnostics;

namespace Rokat.Server.Diagnostics;

/// <summary>Derives request metadata from declared routes without retaining addresses, query strings or headers.</summary>
public static class SafeRequestLogging
{
    public static string Route(HttpContext context)
    {
        // The exception handler clears the current endpoint, but retains its declared metadata here.
        var endpoint = context.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? context.GetEndpoint();
        return (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "Unmatched";
    }

    public static string Method(HttpContext context)
    {
        return context.Request.Method switch
        {
            "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" or "CONNECT" or "TRACE" => context
                .Request.Method,
            _ => "Other"
        };
    }
}
