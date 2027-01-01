namespace Rokat.Domain.Security;

/// <summary>Stores one profile-wide choice. A missing route uses the last active device.</summary>
public sealed class ProfileNotificationRoute
{
    private ProfileNotificationRoute() { }

    public ProfileNotificationRoute(Guid userId)
    {
        if (userId == Guid.Empty) throw new ArgumentException("A profile is required.", nameof(userId));
        UserId = userId;
    }

    public Guid UserId { get; private set; }
    public bool AllDevices { get; private set; }
    public Guid? SelectedDeviceId { get; private set; }

    public DeviceNotificationMode Mode => SelectedDeviceId.HasValue ? DeviceNotificationMode.ThisDeviceOnly
        : AllDevices ? DeviceNotificationMode.AllDevices : DeviceNotificationMode.ActiveDeviceOnly;

    public void Select(DeviceNotificationMode mode, Guid? deviceId = null)
    {
        if (mode is not (DeviceNotificationMode.ActiveDeviceOnly or DeviceNotificationMode.AllDevices
            or DeviceNotificationMode.ThisDeviceOnly))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (deviceId == Guid.Empty || deviceId.HasValue != (mode == DeviceNotificationMode.ThisDeviceOnly))
            throw new ArgumentException("A single-device route requires one destination.", nameof(deviceId));
        AllDevices = mode == DeviceNotificationMode.AllDevices;
        SelectedDeviceId = deviceId;
    }

    /// <summary>Projects the profile choice and installation opt-out into the original device protocol.</summary>
    public static DeviceNotificationMode ModeFor(ProfileNotificationRoute? route, Guid deviceId,
        DeviceNotificationMode localMode)
    {
        if (localMode == DeviceNotificationMode.Disabled) return DeviceNotificationMode.Disabled;
        if (route?.SelectedDeviceId is { } selected)
            return deviceId == selected ? DeviceNotificationMode.ThisDeviceOnly : DeviceNotificationMode.Disabled;
        return route?.AllDevices == true ? DeviceNotificationMode.AllDevices : DeviceNotificationMode.ActiveDeviceOnly;
    }
}
