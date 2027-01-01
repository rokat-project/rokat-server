using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps server settings and appearance defaults.</summary>
internal static class ServerSettingsModelConfiguration
{
    internal static void ConfigureServerSettings(ModelBuilder modelBuilder)
    {
        var installation = modelBuilder.Entity<ServerInstallationOutbox>();
        installation.ToTable("ServerInstallationOutbox", table =>
            table.HasCheckConstraint("CK_ServerInstallationOutbox_Singleton", "`Id` = 1"));
        installation.HasKey(entity => entity.Id);
        installation.Property(entity => entity.Id).ValueGeneratedNever();
        installation.Property(entity => entity.Payload).HasMaxLength(4096);

        var settings = modelBuilder.Entity<ServerSettings>();
        settings.ToTable("ServerSettings", table =>
            table.HasCheckConstraint("CK_ServerSettings_Singleton", "`Id` = 1"));
        settings.HasKey(entity => entity.Id);
        settings.Property(entity => entity.Id).ValueGeneratedNever();
        settings.Property(entity => entity.InstanceId).IsRequired();
        settings.Property(entity => entity.TransportIdentityKey).HasMaxLength(124).IsRequired();
        settings.Property(entity => entity.CreatorUserId);
        settings.Property(entity => entity.SetupCompleted).HasDefaultValue(true);
        settings.Property(entity => entity.SetupDraftJson).HasColumnType("TEXT");
        settings.Property(entity => entity.SetupDraftRevision).IsConcurrencyToken().HasDefaultValue(0L);
        settings.Property(entity => entity.SetupIconImage).HasColumnType("LONGBLOB");
        settings.Property(entity => entity.SetupIconContentType).HasMaxLength(32);
        settings.Property(entity => entity.SetupBannerImage).HasColumnType("LONGBLOB");
        settings.Property(entity => entity.SetupBannerContentType).HasMaxLength(32);
        settings.Property(entity => entity.SetupPasswordHash);
        settings.Property(entity => entity.Name).HasMaxLength(128).IsRequired();
        settings.Property(entity => entity.ServerPasswordHash);
        settings.Property(entity => entity.MessageRetentionDays);
        settings.Property(entity => entity.UserRetentionDays);
        settings.Property(entity => entity.AvatarRetentionDays).HasDefaultValue(0);
        settings.Property(entity => entity.LogRetentionDays).HasDefaultValue(30);
        settings.Property(entity => entity.ServiceRetentionDays).HasDefaultValue(1);
        settings.Property(entity => entity.MinimumFreeDiskPercent).HasDefaultValue(10);
        settings.Property(entity => entity.DeviceHistoryRetentionDays).HasDefaultValue(90);
        settings.Property(entity => entity.MetricsCollectionEnabled);
        settings.Property(entity => entity.AppearanceDescription).HasMaxLength(2048);
        settings.Property(entity => entity.ServerRules).HasMaxLength(8000);
        settings.Property(entity => entity.BannerImage).HasField("_bannerImage")
            .UsePropertyAccessMode(PropertyAccessMode.Field);
        settings.Property(entity => entity.BannerContentType).HasMaxLength(32).IsRequired()
            .HasDefaultValue("image/jpeg");
        settings.Property(entity => entity.BannerCropX).HasDefaultValue(.5);
        settings.Property(entity => entity.BannerCropY).HasDefaultValue(.5);
        settings.Property(entity => entity.BannerCropScale).HasDefaultValue(1d);
        settings.Property(entity => entity.CoverImage).HasField("_coverImage")
            .UsePropertyAccessMode(PropertyAccessMode.Field);
        settings.Property(entity => entity.CoverContentType).HasMaxLength(32);
        settings.Property(entity => entity.CoverColor).HasMaxLength(7);
        settings.Property(entity => entity.CoverCropX).HasDefaultValue(.5);
        settings.Property(entity => entity.CoverCropY).HasDefaultValue(.5);
        settings.Property(entity => entity.CoverCropScale).HasDefaultValue(1d);

        var coverOriginals = modelBuilder.Entity<ServerCoverOriginal>();
        coverOriginals.HasKey(entity => entity.Id);
        coverOriginals.Property(entity => entity.Id).ValueGeneratedNever();
        coverOriginals.Property(entity => entity.Content).HasField("_content")
            .UsePropertyAccessMode(PropertyAccessMode.Field).IsRequired();
        coverOriginals.HasOne<ServerSettings>().WithOne().HasForeignKey<ServerCoverOriginal>(entity => entity.Id)
            .OnDelete(DeleteBehavior.Cascade);

        var bannerOriginals = modelBuilder.Entity<ServerBannerOriginal>();
        bannerOriginals.HasKey(entity => entity.Id);
        bannerOriginals.Property(entity => entity.Id).ValueGeneratedNever();
        bannerOriginals.Property(entity => entity.Content).HasField("_content")
            .UsePropertyAccessMode(PropertyAccessMode.Field).IsRequired();
        bannerOriginals.HasOne<ServerSettings>().WithOne().HasForeignKey<ServerBannerOriginal>(entity => entity.Id)
            .OnDelete(DeleteBehavior.Cascade);
        settings.Property(entity => entity.LightAccentColor).HasMaxLength(7).IsRequired().HasDefaultValue("#8E472C");
        settings.Property(entity => entity.DarkAccentColor).HasMaxLength(7).IsRequired().HasDefaultValue("#DC9868");
        settings.Property(entity => entity.AppearanceVersion).IsConcurrencyToken().HasDefaultValue(1L);
        settings.Property(entity => entity.MaximumScreenSharePreset).HasDefaultValue(5);
        settings.Property(entity => entity.MaximumMicrophoneBitrateKbps).HasDefaultValue(256);
        settings.Property(entity => entity.MediaQualityVersion).IsConcurrencyToken().HasDefaultValue(1L);
        settings.Property(entity => entity.AfkChannelId);
        settings.Property(entity => entity.AfkName).HasMaxLength(128).HasDefaultValue("АФК").IsRequired();
        settings.Property(entity => entity.AfkTimeoutMinutes).HasDefaultValue(15);
        settings.Property(entity => entity.AfkVersion).IsConcurrencyToken().HasDefaultValue(1L);
        settings.Property(entity => entity.RuntimeSettingsVersion).IsConcurrencyToken().HasDefaultValue(1L);
        settings.Property(entity => entity.MaximumVoiceParticipantsPerRoom).HasDefaultValue(16);
        settings.Property(entity => entity.MaximumActiveVoiceRooms).HasDefaultValue(128);
        settings.Property(entity => entity.MaximumActiveVoicePeers).HasDefaultValue(512);
        settings.Property(entity => entity.MaximumActiveForumTopics).HasDefaultValue(1000);
        settings.Property(entity => entity.DefaultBotTimeZone).HasMaxLength(128).IsRequired().HasDefaultValue("UTC");
        settings.HasOne<Channel>().WithMany().HasForeignKey(entity => entity.StartTextChannelId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
