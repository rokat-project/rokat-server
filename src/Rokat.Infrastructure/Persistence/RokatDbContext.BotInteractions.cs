using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps private bot interaction lifecycles and recovery streams with database-enforced receipt identities.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<BotInteraction> BotInteractions => Set<BotInteraction>();
    public DbSet<BotInteractionStream> BotInteractionStreams => Set<BotInteractionStream>();
    public DbSet<BotInteractionEvent> BotInteractionEvents => Set<BotInteractionEvent>();

    public DbSet<BotResultAttachment> BotResultAttachments => Set<BotResultAttachment>();
    public DbSet<BotInteractionResult> BotInteractionResults => Set<BotInteractionResult>();

    private static void ConfigureBotInteractions(ModelBuilder model,
        ValueConverter<DateTimeOffset, long> timestamp, ValueConverter<DateTimeOffset?, long?> nullableTimestamp)
    {
        model.Entity<BotResultAttachment>(entity =>
        {
            entity.ToTable("BotResultAttachments");
            entity.HasKey(x => new { x.ResultId, x.FileId });
            entity.Property(x => x.Name).HasMaxLength(255);
            entity.Property(x => x.ContentType).HasMaxLength(255);
        });
        model.Entity<BotInteractionResult>(entity =>
        {
            entity.ToTable("BotInteractionResults");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.InteractionId, x.CreatedAt });
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.MessageJson).HasColumnType("TEXT");
            entity.Property(x => x.CreatedAt).HasConversion(timestamp);
        });
        model.Entity<BotInteraction>(entity =>
        {
            entity.ToTable("BotInteractions");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.UserId, x.RequestId }).IsUnique();
            entity.HasIndex(x => new { x.InstallationId, x.State, x.CreatedAt });
            entity.HasIndex(x => x.ExpiresAt);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.RequestHash).HasMaxLength(64);
            entity.Property(x => x.CommandSignature).HasMaxLength(64);
            entity.Property(x => x.CommandKey).HasMaxLength(64);
            entity.Property(x => x.UserDisplayName).HasMaxLength(128);
            entity.Property(x => x.Content).HasMaxLength(4000);
            entity.Property(x => x.ErrorCode).HasMaxLength(64);
            entity.Property(x => x.ResponseHash).HasMaxLength(64);
            entity.Property(x => x.CommandJson).HasColumnType("TEXT");
            entity.Property(x => x.ArgumentsJson).HasColumnType("TEXT");
            entity.Property(x => x.ContextJson).HasColumnType("TEXT");
            entity.Property(x => x.ComponentKey).HasMaxLength(32);
            entity.Property(x => x.CreatedAt).HasConversion(timestamp);
            entity.Property(x => x.ExpiresAt).HasConversion(timestamp);
            entity.Ignore(x => x.IsPending);
            entity.Ignore(x => x.ResponseDeadlineAt);
        });
        model.Entity<BotInteractionStream>(entity =>
        {
            entity.ToTable("BotInteractionStreams");
            entity.HasKey(x => x.InstallationId);
            entity.Property(x => x.Sequence).IsConcurrencyToken();
        });
        model.Entity<BotInteractionEvent>(entity =>
        {
            entity.ToTable("BotInteractionEvents");
            entity.HasKey(x => x.EventId);
            entity.HasIndex(x => new { x.InstallationId, x.Sequence }).IsUnique();
            entity.HasIndex(x => new { x.NotifiedAt, x.CreatedAt });
            entity.HasIndex(x => x.ExpiresAt);
            entity.Property(x => x.Payload).HasColumnType("TEXT");
            entity.Property(x => x.CreatedAt).HasConversion(timestamp);
            entity.Property(x => x.ExpiresAt).HasConversion(timestamp);
            entity.Property(x => x.NotifiedAt).HasConversion(nullableTimestamp);
        });
    }
}
