namespace Rokat.Domain.Security;

/// <summary>Defines inactivity expiry while preserving creator and server administrator profiles.</summary>
public static class UserRetentionPolicy
{
    public static void Validate(int? days)
    {
        if (days is <= 0 or > 36500) throw new ArgumentOutOfRangeException(nameof(days));
    }

    public static DateTimeOffset Cutoff(DateTimeOffset now, int days)
    {
        Validate(days);
        var age = TimeSpan.FromDays(days);
        return now - DateTimeOffset.MinValue < age ? DateTimeOffset.MinValue : now.Subtract(age);
    }

    public static bool ShouldRemove(User user, Guid? creatorId, bool isAdministrator, int? days,
        DateTimeOffset now)
    {
        return days is { } value && !user.IsBot && user.Id != creatorId && !isAdministrator &&
               (user.LastSeenAt ?? user.JoinedAt) is { } activity && activity < Cutoff(now, value);
    }
}
