using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps profiles, connection links and durable authentication credentials.</summary>
internal static class AuthenticationModelConfiguration
{
    internal static void ConfigureAuthentication(ModelBuilder modelBuilder,
        ValueConverter<DateTimeOffset, long> unixMilliseconds,
        ValueConverter<DateTimeOffset?, long?> nullableUnixMilliseconds)
    {
        var users = modelBuilder.Entity<User>();
        var links = modelBuilder.Entity<TrackedConnectionLink>();
        links.ToTable("ConnectionLinks");
        links.HasKey(link => link.Id);
        links.Property(link => link.Code).HasMaxLength(32).IsRequired();
        links.Property(link => link.Name).HasMaxLength(80).IsRequired();
        links.Property(link => link.CreatedAt).HasConversion(unixMilliseconds);
        links.Property(link => link.ExpiresAt).HasConversion(nullableUnixMilliseconds);
        links.Property(link => link.RevokedAt).HasConversion(nullableUnixMilliseconds);
        links.HasIndex(link => link.Code).IsUnique();
        links.HasIndex(link => link.CreatedAt);
        var linkUses = modelBuilder.Entity<ConnectionLinkUse>();
        linkUses.ToTable("ConnectionLinkUses");
        linkUses.HasKey(use => new { use.LinkId, use.UserId });
        linkUses.Property(use => use.ConnectedAt).HasConversion(unixMilliseconds);
        linkUses.HasOne<TrackedConnectionLink>().WithMany().HasForeignKey(use => use.LinkId)
            .OnDelete(DeleteBehavior.Cascade);
        // Keep aggregate history when a profile is removed; no profile secret or device evidence is stored here.

        users.ToTable("Users");
        users.HasKey(entity => entity.Id);
        users.Property(entity => entity.BotInstallationId);
        users.Ignore(entity => entity.IsBot);
        users.HasIndex(entity => entity.BotInstallationId).IsUnique();
        users.Property(entity => entity.DisplayName).HasMaxLength(128).IsRequired();
        users.Property(entity => entity.IsAnonymized).HasDefaultValue(false);
        users.HasIndex(entity => new { entity.IsAnonymized, entity.Id });
        users.HasIndex(entity => new { entity.IsAnonymized, entity.JoinedAt, entity.Id });
        users.Property(entity => entity.LastSeenAt).HasConversion(nullableUnixMilliseconds);
        users.Property(entity => entity.LastVisibleSeenAt).HasConversion(nullableUnixMilliseconds);
        users.Property(entity => entity.PresencePreference).HasDefaultValue(PresencePreference.Online);
        users.Property(entity => entity.AvatarVersion).IsConcurrencyToken().HasDefaultValue(0L);
        users.Property(entity => entity.AvatarStorageKey).HasMaxLength(64);
        users.Property(entity => entity.AvatarContentType).HasMaxLength(32);
        users.Property(entity => entity.AvatarSize).HasDefaultValue(0L);
        users.HasIndex(entity => entity.AvatarStorageKey);
        users.Property(entity => entity.BannerVersion).HasDefaultValue(0L);
        users.Property(entity => entity.BannerStorageKey).HasMaxLength(64);
        users.Property(entity => entity.BannerContentType).HasMaxLength(32);
        users.Property(entity => entity.BannerSize).HasDefaultValue(0L);
        users.HasIndex(entity => entity.BannerStorageKey);
        users.Property(entity => entity.ProfileVersion).IsConcurrencyToken().HasDefaultValue(0L);
        users.Property(entity => entity.AboutMe).HasMaxLength(300);
        users.Property(entity => entity.CustomStatus).HasMaxLength(80);
        users.Property(entity => entity.AccentColor).HasMaxLength(7);
        users.Property(entity => entity.LinksJson).HasMaxLength(8192).HasDefaultValue("[]");
        users.Property(entity => entity.AvatarCropJson).HasMaxLength(256);
        users.Property(entity => entity.BannerCropJson).HasMaxLength(256);
        users.Property(entity => entity.JoinedAt).HasConversion(nullableUnixMilliseconds);
        users.Property(entity => entity.JoinedSourceRecorded).HasDefaultValue(false);
        // Database maintenance keeps direct SQL updates and every decoration mutation in the same indexed projection.
        users.Property<int>("HasDecoration").HasComputedColumnSql("""
                                                                  CASE WHEN `AvatarStorageKey` IS NOT NULL OR `BannerStorageKey` IS NOT NULL
                                                                      OR `AboutMe` IS NOT NULL OR `CustomStatus` IS NOT NULL OR `AccentColor` IS NOT NULL
                                                                      OR `LinksJson` <> '[]' OR `AvatarCropJson` IS NOT NULL OR `BannerCropJson` IS NOT NULL
                                                                      THEN 1 ELSE 0 END
                                                                  """, true);
        users.HasIndex("HasDecoration", nameof(User.LastSeenAt), nameof(User.Id));

        var profile = modelBuilder.Entity<ProfileCredential>();
        profile.ToTable("ProfileCredentials");
        profile.HasKey(entity => entity.UserId);
        profile.Property(entity => entity.Selector).HasMaxLength(128).IsRequired();
        profile.Property(entity => entity.VerifierHash).IsRequired();
        profile.HasIndex(entity => entity.Selector).IsUnique();
        profile.HasOne<User>().WithOne().HasForeignKey<ProfileCredential>(entity => entity.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        var auth = modelBuilder.Entity<AuthSession>();
        auth.ToTable("AuthSessions");
        auth.HasKey(entity => entity.Id);
        auth.Property(entity => entity.AccessTokenSelector).HasMaxLength(128).IsRequired();
        auth.Property(entity => entity.AccessTokenHash).IsRequired();
        auth.Property(entity => entity.AccessExpiresAt).HasConversion(unixMilliseconds);
        auth.Property(entity => entity.RevokedAt).HasConversion(nullableUnixMilliseconds);
        auth.Property(entity => entity.DeviceId);
        auth.HasIndex(entity => new { entity.UserId, entity.DeviceId, entity.RevokedAt });
        auth.HasIndex(entity => entity.AccessTokenSelector).IsUnique();
        auth.HasIndex(entity => new { entity.AccessExpiresAt, entity.Id });
        auth.HasIndex(entity => new { entity.RevokedAt, entity.Id });
        auth.HasOne<User>().WithMany().HasForeignKey(entity => entity.UserId).OnDelete(DeleteBehavior.Cascade);

        var devices = modelBuilder.Entity<UserDevice>();
        devices.ToTable("UserDevices");
        devices.HasKey(device => device.Id);
        devices.Property(device => device.Name).HasMaxLength(80).IsRequired();
        devices.Property(device => device.DeviceSecretHash).HasMaxLength(128).IsRequired();
        devices.Property(device => device.ProfileIdentityPublicKey).HasMaxLength(1024);
        devices.Property(device => device.CreatedAt).HasConversion(unixMilliseconds);
        devices.Property(device => device.LastSeenAt).HasConversion(nullableUnixMilliseconds);
        devices.Property(device => device.RevokedAt).HasConversion(nullableUnixMilliseconds);
        devices.Property(device => device.NotificationMode).HasConversion<string>().HasMaxLength(32)
            .HasDefaultValue(Domain.Security.DeviceNotificationMode.ActiveDeviceOnly);
        devices.HasIndex(device => new { device.UserId, device.RevokedAt });
        devices.HasOne<User>().WithMany().HasForeignKey(device => device.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
