namespace Rokat.Domain.Network;

/// <summary>Stores server-owned Rokat Network options, retention and exact allocated storage usage.</summary>
public sealed class NetworkSettings
{
    public const long DefaultQuotaBytes = 100L * 1024 * 1024;
    public const int DefaultRetentionDays = 30;

    public int Id { get; private set; } = 1;
    public long Revision { get; private set; }
    public bool Enabled { get; private set; } = true;
    public bool Profiles { get; private set; } = true;
    public bool Recommendations { get; private set; } = true;
    public bool Publication { get; private set; } = true;
    public long QuotaBytes { get; private set; } = DefaultQuotaBytes;
    public string Categories { get; private set; } = string.Empty;
    public string Tags { get; private set; } = string.Empty;
    public string Language { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public long UsedBytes { get; private set; }
    public int RetentionDays { get; private set; } = DefaultRetentionDays;
    public long ProfileBytes { get; private set; }
    public long RecommendationBytes { get; private set; }
    public int CopyCount { get; private set; }

    /// <summary>Applies validated options and advances the optimistic concurrency revision.</summary>
    public void Apply(bool enabled, bool profiles, bool recommendations, bool publication, long quotaBytes,
        string categories, string tags, string language, string description)
    {
        if (quotaBytes <= 0 || categories.Length > 256 || tags.Length > 512 || language.Length > 32 || description.Length > 1024)
            throw new ArgumentOutOfRangeException(nameof(quotaBytes), "Invalid Rokat Network settings.");
        Revision = checked(Revision + 1);
        Enabled = enabled;
        Profiles = profiles;
        Recommendations = recommendations;
        Publication = publication;
        QuotaBytes = quotaBytes;
        Categories = categories;
        Tags = tags;
        Language = language;
        Description = description;
    }

    /// <summary>Adjusts the independent inactivity period.</summary>
    public void SetRetentionDays(int days)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(days);
        if (RetentionDays == days) return;
        RetentionDays = days;
        Revision = checked(Revision + 1);
    }

    /// <summary>Bounds very long retention periods at the earliest representable UTC instant.</summary>
    public DateTimeOffset Cutoff(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return RetentionDays > (utc - DateTimeOffset.MinValue).TotalDays
            ? DateTimeOffset.MinValue : utc.AddDays(-RetentionDays);
    }

    /// <summary>Atomically changes allocated bytes while preventing negative accounting.</summary>
    private void AdjustUsage(long delta)
    {
        var next = checked(UsedBytes + delta);
        if (next < 0) throw new InvalidOperationException("Rokat Network storage accounting cannot become negative.");
        if (next > QuotaBytes && delta > 0) throw new InvalidOperationException("Rokat Network storage quota exceeded.");
        UsedBytes = next;
    }

    public void AdjustProfileUsage(long delta, int copyDelta)
    {
        AdjustUsage(delta);
        ProfileBytes = checked(ProfileBytes + delta);
        CopyCount = checked(CopyCount + copyDelta);
        if (ProfileBytes < 0 || CopyCount < 0) throw new InvalidOperationException("Invalid Network profile accounting.");
    }

    public void AdjustRecommendationUsage(long delta)
    {
        AdjustUsage(delta);
        RecommendationBytes = checked(RecommendationBytes + delta);
        if (RecommendationBytes < 0) throw new InvalidOperationException("Invalid Network recommendation accounting.");
    }
}
