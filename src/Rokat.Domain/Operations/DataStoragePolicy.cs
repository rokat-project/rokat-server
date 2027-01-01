namespace Rokat.Domain.Operations;

/// <summary>Validates a complete retention policy before any server setting is modified.</summary>
public sealed class DataStoragePolicy
{
    public DataStoragePolicy(int messageDays, int userDays, int avatarDays, int logDays, int serviceDays,
        int minimumFreeDiskPercent, int deviceHistoryDays)
    {
        if (messageDays < 0 || avatarDays < 0 || logDays <= 0 || serviceDays <= 0 ||
            minimumFreeDiskPercent is < 1 or > 99 || deviceHistoryDays <= 0)
            throw new ArgumentOutOfRangeException(nameof(messageDays), "Invalid data storage policy.");
        UserDays = userDays == 0 ? null : userDays;
        Security.UserRetentionPolicy.Validate(UserDays);
        MessageDays = messageDays == 0 ? null : messageDays;
        AvatarDays = avatarDays;
        LogDays = logDays;
        ServiceDays = serviceDays;
        MinimumFreeDiskPercent = minimumFreeDiskPercent;
        DeviceHistoryDays = deviceHistoryDays;
    }

    public int? MessageDays { get; }
    public int? UserDays { get; }
    public int AvatarDays { get; }
    public int LogDays { get; }
    public int ServiceDays { get; }
    public int MinimumFreeDiskPercent { get; }
    public int DeviceHistoryDays { get; }
}
