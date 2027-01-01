using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Operations;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps announcement posts and the server's feed selection settings.</summary>
public sealed partial class RokatDbContext
{
    private static void ConfigureNews(ModelBuilder modelBuilder, ValueConverter<DateTimeOffset, long> time)
    {
        modelBuilder.Entity<NewsActivity>(entity =>
        {
            entity.ToTable("NewsActivities");
            entity.HasKey(activity => activity.Id);
            entity.Property(activity => activity.Id).ValueGeneratedOnAdd();
            entity.Property(activity => activity.OccurredAtUtc).HasConversion(time).IsRequired();
            entity.HasIndex(activity => new { activity.ChannelId, activity.SelectionId, activity.Id });
        });

        modelBuilder.Entity<NewsChannelSetting>(entity =>
        {
            entity.ToTable("NewsChannelSettings");
            entity.HasKey(setting => setting.Id);
            entity.Property(setting => setting.Id).ValueGeneratedNever();
            entity.Property(setting => setting.ChannelId);
            entity.Property(setting => setting.SelectionId).IsRequired();
            entity.HasOne<Domain.Channels.Channel>().WithMany().HasForeignKey(setting => setting.ChannelId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
