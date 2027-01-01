namespace Rokat.Domain.Operations;

/// <summary>Computes retention boundaries without overflowing for long administrator-selected lifetimes.</summary>
public static class DataRetentionPolicy
{
    public static DateTimeOffset Cutoff(DateTimeOffset now, int days)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(days);
        var utc = now.ToUniversalTime();
        return days > utc.Ticks / TimeSpan.TicksPerDay
            ? DateTimeOffset.MinValue
            : utc.AddTicks(-days * TimeSpan.TicksPerDay);
    }
}
