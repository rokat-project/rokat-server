namespace Rokat.Domain.Channels;

/// <summary>Calculates the historical message cutoff without reading storage or the ambient clock.</summary>
public static class MessageRetentionPolicy
{
    public static DateTimeOffset? GetCutoff(int? retentionDays, DateTimeOffset now)
    {
        if (retentionDays is not { } days) return null;
        if (days <= 0) throw new ArgumentOutOfRangeException(nameof(retentionDays));
        now = now.ToUniversalTime();
        return days > (now - DateTimeOffset.MinValue).TotalDays
            ? DateTimeOffset.MinValue
            : now.AddDays(-days);
    }
}
