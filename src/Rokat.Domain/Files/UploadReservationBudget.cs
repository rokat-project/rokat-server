namespace Rokat.Domain.Files;

/// <summary>Bounds one profile's unfinished uploads while allowing a full-size file and ordinary attachment batches.</summary>
public static class UploadReservationBudget
{
    public const int MaximumPendingUploads = 128;

    public static void RequireCapacity(int pendingCount, long reservedBytes, long requestedBytes,
        long maximumFileSizeBytes, long quotaBytes)
    {
        if (pendingCount < 0 || reservedBytes < 0 || requestedBytes <= 0 ||
            maximumFileSizeBytes <= 0 || quotaBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(pendingCount));

        // Completing uploads leave this budget. A single permitted file always fits,
        // even when the owner configured its maximum above half the storage quota.
        var maximumReservedBytes = Math.Max(Math.Min(maximumFileSizeBytes, quotaBytes), quotaBytes / 2);
        if (pendingCount >= MaximumPendingUploads || requestedBytes > maximumReservedBytes - reservedBytes)
            throw new FileRuleException(FileRuleFailure.UploadRateLimited,
                "Complete or cancel unfinished uploads before reserving more files.");
    }
}
