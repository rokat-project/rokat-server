namespace Rokat.Application.Security;

/// <summary>Identifies the user and session authenticated by an access credential.</summary>
public sealed record SessionPrincipal(
    Guid UserId,
    Guid SessionId,
    long PasswordVersion,
    Guid? BotInstallationId = null,
    long AuthorizationGeneration = 0,
    DateTimeOffset? ExpiresAt = null,
    Guid? DeviceId = null,
    string? DeviceName = null)
{
    public bool IsBot => BotInstallationId.HasValue;
}
