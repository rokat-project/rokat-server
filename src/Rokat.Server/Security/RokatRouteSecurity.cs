namespace Rokat.Server.Security;

/// <summary>Shares route authentication rules while keeping public access separate from profile rate budgets.</summary>
internal static class RokatRouteSecurity
{
    internal static PathString Path(HttpContext context)
    {
        return context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } route }
            ? new PathString(route)
            : context.Request.Path;
    }

    internal static bool IsApplicationRoute(PathString path)
    {
        return path.StartsWithSegments("/api/v1");
    }

    internal static bool IsMediaSocketRequest(HttpContext context)
    {
        var path = Path(context);
        return context.WebSockets.IsWebSocketRequest && path.Equals("/sfu/rtc", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUpgradedMediaSocket(HttpContext context)
    {
        return IsMediaSocketRequest(context) &&
               context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols;
    }

    internal static bool IsPublic(PathString path)
    {
        return path.Equals(ProtocolConstants.ServerInfoPath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(ProtocolConstants.NetworkRecoverPath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(ProtocolConstants.NetworkCardPath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(ProtocolConstants.ConnectPath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(ProtocolConstants.CancelConnectionPath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(ProtocolConstants.LogoutPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsExemptFromProfileLimits(PathString path)
    {
        return IsPublic(path) || path.Equals(ProtocolConstants.ServerPingPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static string AuthenticationScheme(PathString path)
    {
        return path.StartsWithSegments("/api/v1/admin")
            ? RokatAdminAuthenticationHandler.Scheme
            : RokatAccessAuthenticationHandler.Scheme;
    }
}
