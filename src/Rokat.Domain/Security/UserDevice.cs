namespace Rokat.Domain.Security;

public enum DeviceNotificationMode { AllDevices, ActiveDeviceOnly, ThisDeviceOnly, Disabled }

/// <summary>Represents one independently revocable client installation for a profile.</summary>
public sealed class UserDevice
{
    private UserDevice() { }

    public UserDevice(Guid id, Guid userId, string name, string deviceSecretHash,
        string? profileIdentityPublicKey, DateTimeOffset createdAt)
    {
        if (id == Guid.Empty || userId == Guid.Empty) throw new ArgumentException("Device identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceSecretHash);
        Id = id;
        UserId = userId;
        Name = NormalizeName(name);
        DeviceSecretHash = deviceSecretHash;
        ProfileIdentityPublicKey = profileIdentityPublicKey;
        CreatedAt = createdAt.ToUniversalTime();
        LastSeenAt = CreatedAt;
        NotificationMode = DeviceNotificationMode.ActiveDeviceOnly;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string DeviceSecretHash { get; private set; } = string.Empty;
    public string? ProfileIdentityPublicKey { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? LastSeenAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public DeviceNotificationMode NotificationMode { get; private set; }

    /// <summary>Decides alert eligibility without affecting delivery of the message itself.</summary>
    public static bool AllowsMessageAlert(DeviceNotificationMode mode, Guid deviceId, Guid? activeDevice) =>
        mode switch
        {
            DeviceNotificationMode.AllDevices or DeviceNotificationMode.ThisDeviceOnly => true,
            DeviceNotificationMode.ActiveDeviceOnly => activeDevice is null || activeDevice == deviceId,
            _ => false
        };

    public void Rename(string name) => Name = NormalizeName(name);
    public void MarkSeen(DateTimeOffset at) => LastSeenAt = at.ToUniversalTime();
    public void Revoke(DateTimeOffset at) => RevokedAt ??= at.ToUniversalTime();
    public void SetProfileIdentityPublicKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (ProfileIdentityPublicKey is not null &&
            !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(ProfileIdentityPublicKey), System.Text.Encoding.UTF8.GetBytes(key)))
            throw new InvalidOperationException("The profile identity public key is immutable.");
        ProfileIdentityPublicKey = key;
    }
    public void SetNotificationsDisabled(bool disabled) =>
        NotificationMode = disabled ? DeviceNotificationMode.Disabled : DeviceNotificationMode.ActiveDeviceOnly;

    private static string NormalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 80)
            throw new ArgumentException("The device name is invalid.", nameof(name));
        return name.Trim();
    }
}
