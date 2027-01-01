using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps moderation rules and the device evidence used for admission decisions.</summary>
internal static class BanModelConfiguration
{
    internal static void ConfigureBansAndDevices(ModelBuilder modelBuilder,
        ValueConverter<DateTimeOffset, long> unixMilliseconds,
        ValueConverter<DateTimeOffset?, long?> nullableUnixMilliseconds)
    {
        var bans = modelBuilder.Entity<BanRule>();
        bans.ToTable("BanRules");
        bans.HasKey(x => x.Id);
        bans.Property(x => x.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        bans.Property(x => x.ExpiresAt).HasConversion(nullableUnixMilliseconds);
        bans.Property(x => x.RevokedAt).HasConversion(nullableUnixMilliseconds);
        bans.Property(x => x.Reason).HasMaxLength(512);
        bans.Property(x => x.Version).IsConcurrencyToken();
        bans.HasIndex(x => new { x.RevokedAt, x.ExpiresAt });

        var banReceipts = modelBuilder.Entity<BanCommandReceipt>();
        banReceipts.ToTable("BanCommandReceipts");
        banReceipts.HasKey(x => x.Id);
        banReceipts.Property(x => x.Operation).HasMaxLength(32).IsRequired();
        banReceipts.Property(x => x.PayloadHash).HasMaxLength(64).IsRequired();
        banReceipts.Property(x => x.BanId).IsRequired();
        banReceipts.Property(x => x.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        banReceipts.Property(x => x.RevokedSessionIdsJson).HasMaxLength(1_048_576).IsRequired();
        banReceipts.HasIndex(x => x.BanId);
        banReceipts.HasIndex(x => x.CreatedAt);

        var banCommandLocks = modelBuilder.Entity<BanCommandLock>();
        banCommandLocks.ToTable("BanCommandLocks");
        banCommandLocks.HasKey(x => x.Id);
        banCommandLocks.Property(x => x.Version).IsRequired();
        banCommandLocks.HasData(new { Id = 1, Version = 0L });

        var kickReceipts = modelBuilder.Entity<ProfileKickReceipt>();
        kickReceipts.HasKey(x => x.RequestId);
        kickReceipts.Property(x => x.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        kickReceipts.HasIndex(x => x.CreatedAt);

        var fingerprints = modelBuilder.Entity<BanFingerprint>();
        fingerprints.ToTable("BanFingerprints");
        fingerprints.HasKey(x => x.Id);
        fingerprints.Property(x => x.Kind).HasConversion<int>().IsRequired();
        fingerprints.Property(x => x.Index).HasMaxLength(128).IsRequired();
        fingerprints.Property(x => x.ProtectedValue).HasMaxLength(4096).IsRequired();
        fingerprints.HasIndex(x => new { x.Kind, x.Index });
        fingerprints.HasOne<BanRule>().WithMany().HasForeignKey(x => x.BanRuleId).OnDelete(DeleteBehavior.Cascade);
        fingerprints.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);

        var hwid = modelBuilder.Entity<HwidComponent>();
        hwid.ToTable("BanHwidComponents");
        hwid.HasKey(x => x.Id);
        hwid.Property(x => x.Kind).HasMaxLength(64).IsRequired();
        hwid.Property(x => x.Index).HasMaxLength(128).IsRequired();
        hwid.Property(x => x.ProtectedValue).HasMaxLength(4096).IsRequired();
        hwid.HasIndex(x => new { x.Kind, x.Index });
        hwid.HasOne<BanFingerprint>().WithMany(x => x.HwidComponents).HasForeignKey(x => x.BanFingerprintId)
            .OnDelete(DeleteBehavior.Cascade);
        fingerprints.Navigation(x => x.HwidComponents).HasField("_hwidComponents")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        var sessionFingerprints = modelBuilder.Entity<SessionFingerprint>();
        sessionFingerprints.ToTable("SessionFingerprints");
        sessionFingerprints.HasKey(x => x.AuthSessionId);
        sessionFingerprints.Property(x => x.IpIndex).HasMaxLength(128);
        sessionFingerprints.Property(x => x.ClientVersion).HasMaxLength(128);
        sessionFingerprints.Property(x => x.ObservedAt).HasConversion(unixMilliseconds).IsRequired();
        sessionFingerprints.HasIndex(x => new { x.UserId, x.ObservedAt });
        sessionFingerprints.HasIndex(x => new { x.UserId, x.IpIndex });
        sessionFingerprints.HasOne<AuthSession>().WithMany().HasForeignKey(x => x.AuthSessionId)
            .OnDelete(DeleteBehavior.Cascade);
        sessionFingerprints.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        sessionFingerprints.HasOne<ProfileDevice>().WithMany().HasForeignKey(x => x.ProfileDeviceId)
            .OnDelete(DeleteBehavior.SetNull);

        var sessionComponents = modelBuilder.Entity<SessionFingerprintComponent>();
        sessionComponents.ToTable("SessionFingerprintComponents");
        sessionComponents.HasKey(x => x.Id);
        sessionComponents.Property(x => x.Kind).HasMaxLength(64).IsRequired();
        sessionComponents.Property(x => x.Index).HasMaxLength(128).IsRequired();
        sessionComponents.HasIndex(x => new { x.Kind, x.Index });
        sessionComponents.HasOne<SessionFingerprint>().WithMany(x => x.HwidComponents)
            .HasForeignKey(x => x.AuthSessionId).OnDelete(DeleteBehavior.Cascade);
        sessionFingerprints.Navigation(x => x.HwidComponents).HasField("_hwidComponents")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        var devices = modelBuilder.Entity<ProfileDevice>();
        devices.ToTable("ProfileDevices");
        devices.HasKey(x => x.Id);
        devices.Property(x => x.FingerprintIndex).HasMaxLength(128).IsRequired();
        devices.Property(x => x.FirstSeenAt).HasConversion(unixMilliseconds).IsRequired();
        devices.Property(x => x.LastSeenAt).HasConversion(unixMilliseconds).IsRequired();
        devices.HasIndex(x => new { x.UserId, x.FingerprintIndex }).IsUnique();
        devices.HasIndex(x => new { x.LastSeenAt, x.Id });
        devices.HasIndex(x => new { x.UserId, x.LastSeenAt, x.Id });
        devices.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var deviceComponents = modelBuilder.Entity<ProfileDeviceComponent>();
        deviceComponents.ToTable("ProfileDeviceComponents");
        deviceComponents.HasKey(x => x.Id);
        deviceComponents.Property(x => x.Kind).HasMaxLength(64).IsRequired();
        deviceComponents.Property(x => x.Index).HasMaxLength(128).IsRequired();
        deviceComponents.Property(x => x.ProtectedValue).HasMaxLength(4096).IsRequired();
        deviceComponents.HasIndex(x => new { x.DeviceId, x.Kind }).IsUnique();
        deviceComponents.HasOne<ProfileDevice>().WithMany(x => x.Components)
            .HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        devices.Navigation(x => x.Components).HasField("_components")
            .UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
