namespace Rokat.Domain.Files;

/// <summary>Protects one message's attachment count and total byte budget while sources are resolved.</summary>
public sealed class AttachmentBudget
{
    public const int MaximumCount = 10;
    public const long MaximumTotalBytes = 524_288_000;
    private long _bytes;

    public static void RequireCount(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > MaximumCount)
            throw new FileRuleException(FileRuleFailure.FileCountExceeded,
                "A message cannot contain more than ten files.");
    }

    public void Include(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes > MaximumTotalBytes - _bytes)
            throw new FileRuleException(FileRuleFailure.FileSumExceeded,
                "Message attachments exceed the total size limit.");
        _bytes += bytes;
    }
}
