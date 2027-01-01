namespace Rokat.Domain.Files;

/// <summary>Requires a persistent observation period before deleting an immutable physical object without metadata.</summary>
public sealed class OrphanFileObject
{
    private OrphanFileObject()
    {
    }

    public OrphanFileObject(string storageKey, long size, DateTimeOffset lastWriteAt, DateTimeOffset detectedAt)
    {
        if (storageKey.Length != 64 || storageKey.Any(x => !char.IsAsciiHexDigitLower(x)))
            throw new ArgumentException("An orphan must have an owned immutable storage key.", nameof(storageKey));
        StorageKey = storageKey;
        Observe(size, lastWriteAt, detectedAt);
    }

    public string StorageKey { get; private set; } = "";
    public long Size { get; private set; }
    public DateTimeOffset LastWriteAt { get; private set; }
    public DateTimeOffset FirstDetectedAt { get; private set; }
    public DateTimeOffset? RetryAfter { get; private set; }

    /// <summary>Restarts the grace period when different physical bytes replace the observed candidate.</summary>
    public void Observe(long size, DateTimeOffset lastWriteAt, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        var normalized = DateTimeOffset.FromUnixTimeMilliseconds(lastWriteAt.ToUnixTimeMilliseconds());
        if (!(FirstDetectedAt == default || Size != size || LastWriteAt != normalized)) return;

        Size = size;
        LastWriteAt = normalized;
        FirstDetectedAt = now.ToUniversalTime();
        RetryAfter = null;
    }

    /// <summary>Yields a temporarily busy physical object instead of retrying the same head indefinitely.</summary>
    public void Defer(DateTimeOffset now)
    {
        RetryAfter = now.ToUniversalTime().AddMinutes(1);
    }
}
