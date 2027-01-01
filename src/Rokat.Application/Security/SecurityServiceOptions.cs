namespace Rokat.Application.Security;

/// <summary>Defines the lifetime of a profile session credential.</summary>
public sealed class SecurityServiceOptions
{
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromDays(30);
}
