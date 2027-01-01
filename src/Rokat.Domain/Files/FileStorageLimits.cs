namespace Rokat.Domain.Files;

/// <summary>Defines valid upload limits and calculates capacity from an explicit storage snapshot.</summary>
public sealed record FileStorageLimits
{
    public FileStorageLimits(long maximumFileSizeBytes, long quotaBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFileSizeBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(quotaBytes, maximumFileSizeBytes);
        MaximumFileSizeBytes = maximumFileSizeBytes;
        QuotaBytes = quotaBytes;
    }

    public long MaximumFileSizeBytes { get; }
    public long QuotaBytes { get; }

    public void RequireLength(long length)
    {
        if (length <= 0 || length > MaximumFileSizeBytes) throw new ArgumentOutOfRangeException(nameof(length));
    }

    public long AvailableBytes(long usedBytes, long reservedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usedBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(reservedBytes);
        return usedBytes >= QuotaBytes || reservedBytes >= QuotaBytes - usedBytes
            ? 0
            : QuotaBytes - usedBytes - reservedBytes;
    }
}
