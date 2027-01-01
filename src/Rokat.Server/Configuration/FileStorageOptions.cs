namespace Rokat.Server.Configuration;

/// <summary>Limits and location for durable file objects and resumable upload staging.</summary>
public sealed class FileStorageOptions
{
    public string RootDirectory { get; set; } = string.Empty;
    public long MaximumFileSizeBytes { get; set; } = 104_857_600;
    public long QuotaBytes { get; set; } = 10_737_418_240;
    public long PreviewBudgetBytes { get; set; } = 268_435_456;
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public int UnfinishedUploadHours { get; set; } = 24;
    public int TemporaryCleanupIntervalMinutes { get; set; } = 60;

    public void Validate()
    {
        if (MaximumFileSizeBytes <= 0)
            throw new InvalidOperationException("Rokat:Files:MaximumFileSizeBytes is out of range.");
        if (QuotaBytes <= 0 || QuotaBytes < MaximumFileSizeBytes)
            throw new InvalidOperationException("Rokat:Files:QuotaBytes must be at least the maximum file size.");
        if (PreviewBudgetBytes < 0 || UnfinishedUploadHours <= 0 || TemporaryCleanupIntervalMinutes <= 0)
            throw new InvalidOperationException("Rokat:Files preview budget and upload TTL are invalid.");
        if (string.IsNullOrWhiteSpace(FfmpegPath) || string.IsNullOrWhiteSpace(FfprobePath))
            throw new InvalidOperationException("Rokat:Files FFmpeg and FFprobe executable paths are required.");
        if (!string.IsNullOrWhiteSpace(RootDirectory)) RootDirectory = RootDirectory.Trim();
    }
}
