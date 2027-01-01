using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps durable room moderation command identities independently of the active SFU session.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<MediaCommandReceipt> MediaCommandReceipts => Set<MediaCommandReceipt>();

    private static void ConfigureMediaReceipts(ModelBuilder modelBuilder,
        ValueConverter<DateTimeOffset, long> unixMilliseconds)
    {
        var receipts = modelBuilder.Entity<MediaCommandReceipt>();
        receipts.ToTable("MediaCommandReceipts");
        receipts.HasKey(x => new { x.ActorId, x.RequestId });
        receipts.Property(x => x.PayloadHash).HasMaxLength(64).IsRequired();
        receipts.Property(x => x.CreatedAt).HasConversion(unixMilliseconds);
        receipts.HasIndex(x => x.CreatedAt);
        receipts.HasIndex(x => x.RestrictionId);
        receipts.HasOne<Channel>().WithMany().HasForeignKey(x => x.ChannelId).OnDelete(DeleteBehavior.Cascade);
    }
}
