using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps monotonic read positions and shared channel preferences for each user profile.</summary>
public static class ProfileSyncModelConfiguration
{
    public static void ConfigureProfileSync(ModelBuilder modelBuilder)
    {
        var routes = modelBuilder.Entity<ProfileNotificationRoute>();
        routes.ToTable("ProfileNotificationRoutes");
        routes.HasKey(item => item.UserId);
        routes.HasOne<User>().WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);

        var positions = modelBuilder.Entity<ProfileReadPosition>();
        positions.ToTable("ProfileReadPositions");
        positions.HasKey(item => new { item.UserId, item.ScopeId });
        positions.Property(item => item.Sequence).IsRequired();
        positions.HasOne<User>().WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);

        var preferences = modelBuilder.Entity<ProfileChannelPreference>();
        preferences.ToTable("ProfileChannelPreferences");
        preferences.HasKey(item => new { item.UserId, item.ScopeId });
        preferences.Property(item => item.IsMuted).IsRequired();
        preferences.HasOne<User>().WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
