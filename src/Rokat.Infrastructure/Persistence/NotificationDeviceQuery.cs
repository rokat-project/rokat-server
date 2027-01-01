using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Security;
using DeviceNotificationMode = Rokat.Domain.Security.DeviceNotificationMode;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Reads live installations with the same effective policy for chat, direct messages and settings.</summary>
public static class NotificationDeviceQuery
{
    public static IQueryable<NotificationDevice> NotificationDevices(this RokatDbContext database) =>
        from device in database.UserDevices.AsNoTracking()
        join policy in database.Set<ProfileNotificationRoute>().AsNoTracking()
            on device.UserId equals policy.UserId into policies
        from route in policies.DefaultIfEmpty()
        where device.RevokedAt == null
        select new NotificationDevice
        {
            Id = device.Id,
            UserId = device.UserId,
            Name = device.Name,
            CreatedAt = device.CreatedAt,
            LastSeenAt = device.LastSeenAt,
            ProfileRoute = route,
            NotificationMode = ProfileNotificationRoute.ModeFor(route, device.Id, device.NotificationMode)
        };
}

public sealed record NotificationDevice
{
    public required Guid Id { get; init; }
    public required Guid UserId { get; init; }
    public required string Name { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public ProfileNotificationRoute? ProfileRoute { get; init; }
    public required DeviceNotificationMode NotificationMode { get; init; }
}
