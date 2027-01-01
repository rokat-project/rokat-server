namespace Rokat.Domain.Files;

/// <summary>Stores the mutable product limits used for new uploads and quota reservations.</summary>
public sealed class FileStorageSettings
{
    private FileStorageSettings()
    {
    }

    public FileStorageSettings(long maximumFileSizeBytes = 104_857_600, long quotaBytes = 10_737_418_240)
    {
        var limits = new FileStorageLimits(maximumFileSizeBytes, quotaBytes);
        MaximumFileSizeBytes = limits.MaximumFileSizeBytes;
        QuotaBytes = limits.QuotaBytes;
    }

    public int Id { get; private set; } = 1;
    public long MaximumFileSizeBytes { get; private set; }
    public long QuotaBytes { get; private set; }
    public long Version { get; private set; }

    public void SetLimits(long maximumFileSizeBytes, long quotaBytes)
    {
        var limits = new FileStorageLimits(maximumFileSizeBytes, quotaBytes);
        var version = Version == 0 ? 1 : checked(Version + 1);
        MaximumFileSizeBytes = limits.MaximumFileSizeBytes;
        QuotaBytes = limits.QuotaBytes;
        Version = version;
    }
}
