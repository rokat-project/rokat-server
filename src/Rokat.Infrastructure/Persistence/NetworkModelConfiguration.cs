using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Network;
using Rokat.Infrastructure.Network;

namespace Rokat.Infrastructure.Persistence;

internal static class NetworkModelConfiguration
{
    public static void ConfigureNetwork(ModelBuilder modelBuilder)
    {
        var decorationExpirations = modelBuilder.Entity<ProfileDecorationExpiration>();
        decorationExpirations.ToTable("ProfileDecorationExpirations");
        decorationExpirations.HasKey(x => x.UserId);
        decorationExpirations.HasOne<Rokat.Domain.Security.User>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var settings = modelBuilder.Entity<NetworkSettings>();
        settings.ToTable("NetworkSettings", table => table.HasCheckConstraint("CK_NetworkSettings_Singleton", "`Id` = 1"));
        settings.HasKey(x => x.Id);
        settings.Property(x => x.Id).ValueGeneratedNever();
        settings.Property(x => x.Revision).IsConcurrencyToken();
        settings.Property(x => x.Categories).HasMaxLength(256).IsRequired();
        settings.Property(x => x.Tags).HasMaxLength(512).IsRequired();
        settings.Property(x => x.Language).HasMaxLength(32).IsRequired();
        settings.Property(x => x.Description).HasMaxLength(1024).IsRequired();
        settings.Property(x => x.ProfileBytes).HasDefaultValue(0L);
        settings.Property(x => x.RecommendationBytes).HasDefaultValue(0L);
        settings.Property(x => x.CopyCount).HasDefaultValue(0);

        var profiles = modelBuilder.Entity<NetworkProfileRecord>();
        profiles.ToTable("NetworkProfileCopies");
        profiles.HasKey(x => x.UserId);
        profiles.Property(x => x.Revision).IsConcurrencyToken();
        profiles.Property(x => x.Generation).IsRequired();
        profiles.Property(x => x.Locator).HasMaxLength(32);
        profiles.Property(x => x.ProofHash).HasMaxLength(32);
        profiles.Property(x => x.Payload).HasColumnType("LONGBLOB");
        profiles.Property(x => x.UpdatedAt).HasConversion(new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.ToUniversalTime().ToUnixTimeMilliseconds() : null,
            value => value.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null));
        profiles.HasOne<Rokat.Domain.Security.User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        profiles.HasIndex(x => x.Locator).IsUnique();

        var devices = modelBuilder.Entity<NetworkProfileDeviceRecord>();
        devices.ToTable("NetworkProfileDevices");
        devices.HasKey(x => new { x.UserId, x.DeviceId });
        devices.Property(x => x.PublicKey).HasMaxLength(128).IsRequired();
        devices.Property(x => x.Envelope).HasMaxLength(256).IsRequired();
        devices.HasOne(x => x.Profile).WithMany(x => x.Devices).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var contributions = modelBuilder.Entity<NetworkContributionRecord>();
        contributions.ToTable("NetworkContributions");
        contributions.HasKey(x => x.UserId);
        contributions.Property(x => x.Revision).IsConcurrencyToken();
        contributions.Property(x => x.Digest).HasMaxLength(32).IsRequired();
        contributions.HasOne<Rokat.Domain.Security.User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var entries = modelBuilder.Entity<NetworkContributionEntryRecord>();
        entries.ToTable("NetworkContributionEntries");
        entries.HasKey(x => new { x.UserId, x.Position });
        entries.Property(x => x.Value).HasMaxLength(2048).IsRequired();
        entries.Property(x => x.ShuffleId).IsRequired();
        entries.HasIndex(x => x.ShuffleId).IsUnique();
        entries.HasOne(x => x.Contribution).WithMany(x => x.Entries).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
