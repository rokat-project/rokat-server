using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Channels;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps forum settings, topic lifecycles and command identities using the shared provider conventions.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<ForumSettings> ForumSettings => Set<ForumSettings>();
    public DbSet<ForumPost> ForumPosts => Set<ForumPost>();
    public DbSet<ForumPostView> ForumPostViews => Set<ForumPostView>();
    public DbSet<ForumCommandReceipt> ForumCommandReceipts => Set<ForumCommandReceipt>();
    public DbSet<ServerEmoji> ServerEmojis => Set<ServerEmoji>();
    public DbSet<ForumQuotaState> ForumQuotaState => Set<ForumQuotaState>();

    private static void ConfigureForums(ModelBuilder model, ValueConverter<DateTimeOffset, long> time,
        ValueConverter<DateTimeOffset?, long?> nullableTime)
    {
        model.Entity<ForumQuotaState>().HasKey(x => x.Id);
        model.Entity<ForumSettings>(e =>
        {
            e.HasKey(x => x.ForumId);
            e.Property(x => x.Guidelines).HasMaxLength(16384);
            e.Property(x => x.DefaultReactionEmoji).HasMaxLength(160);
            e.Property(x => x.AvailableTagsJson).HasMaxLength(8192).HasDefaultValue("[]");
            e.Ignore(x => x.AvailableTags);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasOne<Channel>().WithOne().HasForeignKey<ForumSettings>(x => x.ForumId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ForumPost>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.TagsJson).HasMaxLength(2048).HasDefaultValue("[]");
            e.Property(x => x.TagsSearchIndex).HasMaxLength(512).HasDefaultValue(string.Empty);
            e.Property(x => x.ViewCount).HasDefaultValue(0);
            e.Ignore(x => x.Tags);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.CreatedAt).HasConversion(time);
            e.Property(x => x.LastActivityAt).HasConversion(time);
            e.Property(x => x.AutoArchiveAt).HasConversion(time);
            e.Property(x => x.ArchivedAt).HasConversion(nullableTime);
            e.HasIndex(x => new { x.ForumId, x.IsPinned, x.LastActivityAt, x.Id });
            e.HasIndex(x => new { x.ForumId, x.IsPinned, x.CreatedAt, x.Id });
            e.HasIndex(x => new { x.ArchivedAt, x.IsPinned, x.AutoArchiveAt });
            e.HasOne<Channel>().WithOne().HasForeignKey<ForumPost>(x => x.Id).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ForumPostView>(e =>
        {
            e.HasKey(x => new { x.PostId, x.UserId });
            e.HasOne<ForumPost>().WithMany().HasForeignKey(x => x.PostId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ForumCommandReceipt>(e =>
        {
            e.HasKey(x => new { x.ActorId, x.RequestId });
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasConversion(time).IsRequired();
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.RemovedScopesJson).HasMaxLength(1048576);
            e.HasIndex(x => x.ForumId);
        });
        model.Entity<ServerEmoji>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(32);
            e.Property(x => x.ActiveName).HasMaxLength(32);
            e.HasIndex(x => x.ActiveName).IsUnique();
            e.Property(x => x.ContentType).HasMaxLength(32);
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.DeletedAt).HasConversion(nullableTime);
            e.HasIndex(x => new { x.DeletedAt, x.Name });
            e.HasOne<Rokat.Domain.Files.FileObject>().WithMany().HasForeignKey(x => x.FileId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
