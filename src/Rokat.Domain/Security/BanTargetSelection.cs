using Rokat.Domain.Channels;

namespace Rokat.Domain.Security;

/// <summary>Owns valid combinations of profile, network and device targets and the narrower selection available to members.</summary>
public sealed record BanTargetSelection
{
    public BanTargetSelection(Guid? userId, string? ipAddress, bool hasHardwareSnapshot, bool includeAllDevices,
        Guid? deviceId)
    {
        if (userId is null && string.IsNullOrWhiteSpace(ipAddress) && !hasHardwareSnapshot && deviceId is null)
            throw new ArgumentException("At least one ban target is required.");
        if (userId == Guid.Empty || deviceId == Guid.Empty ||
            (includeAllDevices && (userId is null || deviceId is not null || hasHardwareSnapshot)) ||
            (deviceId is not null && hasHardwareSnapshot))
            throw new ArgumentException("The device ban selection is invalid.");
        UserId = userId;
        IpAddress = ipAddress;
        HasHardwareSnapshot = hasHardwareSnapshot;
        DeviceId = deviceId;
    }

    public Guid? UserId { get; }
    public string? IpAddress { get; }
    public bool HasHardwareSnapshot { get; }
    public Guid? DeviceId { get; }

    public bool AllowsMember(Guid actorId, ChannelPermission permissions)
    {
        return permissions.HasFlag(ChannelPermission.BanMembers) && UserId is { } target && target != actorId &&
               IpAddress is null && !HasHardwareSnapshot && DeviceId is null;
    }
}
