namespace Rokat.Server.Security;

/// <summary>Defines authenticated claims and reads bearer credentials for HTTP and SignalR requests.</summary>
public static class AccessCredentials
{
    public const string ActorKindClaim = "rokat:actor_kind";
    public const string UserIdClaim = "rokat:user_id";
    public const string SessionIdClaim = "rokat:session_id";
    public const string PasswordVersionClaim = "rokat:password_version";

    public static string? BearerToken(HttpRequest request)
    {
        var value = request.Headers.Authorization.FirstOrDefault();
        if (value is not null && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return value[7..].Trim();

        // WebSocket and SSE clients provide credentials through the hub query string.
        if (!(request.Path.StartsWithSegments(ProtocolConstants.AppHubPath) ||
            request.Path.StartsWithSegments("/hubs/v1/bots")))
            return null;

        var queryToken = request.Query["access_token"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(queryToken) ? null : queryToken.Trim();
    }
}
