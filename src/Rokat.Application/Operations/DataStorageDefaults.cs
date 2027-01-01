using Rokat.Domain.Operations;

namespace Rokat.Application.Operations;

/// <summary>Provides host-configured initial storage rules; a saved database policy remains authoritative.</summary>
public sealed class DataStorageDefaults
{
    public int MessageRetentionDays { get; set; }
    public int UserRetentionDays { get; set; }
    public int AvatarRetentionDays { get; set; }
    public int LogRetentionDays { get; set; } = 30;
    public int ServiceRetentionDays { get; set; } = 1;
    public int MinimumFreeDiskPercent { get; set; } = 10;
    public int DeviceHistoryRetentionDays { get; set; } = 90;

    public void Validate() => _ = CreatePolicy();

    public void ApplyTo(ServerSettings settings) => settings.SetDataStorageSettings(CreatePolicy());

    private DataStoragePolicy CreatePolicy() => new(MessageRetentionDays, UserRetentionDays,
        AvatarRetentionDays, LogRetentionDays, ServiceRetentionDays, MinimumFreeDiskPercent,
        DeviceHistoryRetentionDays);
}
