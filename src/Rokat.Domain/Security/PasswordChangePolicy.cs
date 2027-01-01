namespace Rokat.Domain.Security;

/// <summary>Validates explicit server password changes before they enter a transactional security operation.</summary>
public static class PasswordChangePolicy
{
    private const int MinimumLength = 8;
    public const int MaximumLength = 256;

    public static PasswordChangeDecision Validate(string? password, bool revokeExistingSessions)
    {
        if (password is not null && (string.IsNullOrWhiteSpace(password) ||
                                     password.Length < MinimumLength || password.Length > MaximumLength))
            throw new ArgumentException(
                $"A server password must contain between {MinimumLength} and {MaximumLength} characters and cannot be whitespace only.",
                nameof(password));

        return new PasswordChangeDecision(password, revokeExistingSessions);
    }
}

public sealed record PasswordChangeDecision(string? Password, bool RevokeExistingSessions);
