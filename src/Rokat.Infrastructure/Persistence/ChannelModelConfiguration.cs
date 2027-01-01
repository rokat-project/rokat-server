using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps channel permissions, messages and durable application events.</summary>
internal static class ChannelModelConfiguration
{
    internal static void ConfigureChannels(ModelBuilder modelBuilder,
        ValueConverter<DateTimeOffset?, long?> nullableUnixMilliseconds,
        ValueConverter<DateTimeOffset, long> unixMilliseconds, bool isSqlite)
    {
        var roles = modelBuilder.Entity<Role>();
        roles.ToTable("Roles");
        roles.HasKey(entity => entity.Id);
        roles.Property(entity => entity.Name).HasMaxLength(128).IsRequired();
        roles.Property(entity => entity.Color).HasMaxLength(7);
        roles.Property(entity => entity.Position).IsRequired().HasDefaultValue(0);
        roles.Property(entity => entity.PermissionMask).HasConversion<long>().IsRequired();
        roles.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
        roles.HasIndex(entity => entity.Name).IsUnique();

        var userRoles = modelBuilder.Entity<UserRole>();
        userRoles.ToTable("UserRoles");
        userRoles.HasKey(entity => new { entity.UserId, entity.RoleId });
        userRoles.HasOne<User>().WithMany().HasForeignKey(entity => entity.UserId).OnDelete(DeleteBehavior.Cascade);
        userRoles.HasOne<Role>().WithMany().HasForeignKey(entity => entity.RoleId).OnDelete(DeleteBehavior.Cascade);

        var channels = modelBuilder.Entity<Channel>();
        channels.ToTable("Channels",
            table => table.HasCheckConstraint("CK_Channels_CategoryRoot", "`Type` <> 2 OR `ParentId` IS NULL"));
        channels.HasKey(entity => entity.Id);
        channels.Property(entity => entity.Type).HasConversion<int>().IsRequired();
        channels.Property(entity => entity.Name).HasMaxLength(128).IsRequired();
        channels.Property(entity => entity.IconKey).HasMaxLength(64);
        channels.Property(entity => entity.Position).IsRequired();
        channels.Property(entity => entity.MaxParticipants);
        channels.Property(entity => entity.MicrophoneBitrateKbps).HasDefaultValue(64);
        channels.Property(entity => entity.TemporaryOwnerId);
        channels.Ignore(entity => entity.IsTemporary);
        channels.HasIndex(entity => entity.TemporaryOwnerId);
        channels.Property(entity => entity.ArchivedAt).HasConversion(nullableUnixMilliseconds);
        // A message or reaction does not change the settings revision. Keep both cursors
        // in the optimistic write check so stale writers cannot reuse a sequence.
        channels.Property(entity => entity.MessageSequence).IsConcurrencyToken().IsRequired();
        channels.Property(entity => entity.EventSequence).IsConcurrencyToken().IsRequired();
        channels.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
        channels.HasOne<Channel>().WithMany().HasForeignKey(entity => entity.ParentId)
            .OnDelete(DeleteBehavior.Restrict);
        channels.HasIndex(entity => new { entity.ParentId, entity.Position });

        var messages = modelBuilder.Entity<Message>();
        messages.ToTable("Messages");
        messages.HasKey(entity => entity.Id);
        messages.Property(entity => entity.OriginalContentHash).HasMaxLength(128).IsRequired();
        messages.Property(entity => entity.ReplyToMessageId);
        messages.Property(entity => entity.Content).HasMaxLength(16_384).IsRequired();
        messages.Property(entity => entity.UseMarkdown).IsRequired();
        messages.Property(entity => entity.MentionedProfileIdsJson).IsRequired();
        messages.Property(entity => entity.ProfileMentionsJson).IsRequired();
        messages.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
        messages.Property(entity => entity.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        messages.Property(entity => entity.EditedAt).HasConversion(nullableUnixMilliseconds);
        messages.Property(entity => entity.IsDeleted).IsRequired();
        messages.Property(entity => entity.HasRemovedAttachments).IsRequired();
        messages.HasIndex(entity => new { entity.ChannelId, entity.Sequence }).IsUnique();
        messages.HasIndex(entity => new { entity.AuthorId, entity.ClientMessageId }).IsUnique();
        messages.HasIndex(entity => entity.ChannelId);
        messages.HasIndex(entity => new { entity.IsDeleted, entity.EditedAt, entity.Id });
        // SQLite recognizes the live-row predicate; MariaDB uses a boolean-prefix composite index.
        if (isSqlite)
            messages.HasIndex(entity => new { entity.CreatedAt, entity.Id }).HasDatabaseName("IX_Messages_Retention")
                .HasFilter("NOT `IsDeleted`");
        else
            messages.HasIndex(entity => new { entity.IsDeleted, entity.CreatedAt, entity.Id })
                .HasDatabaseName("IX_Messages_Retention");
        messages.HasOne<Channel>().WithMany().HasForeignKey(entity => entity.ChannelId)
            .OnDelete(DeleteBehavior.Restrict);
        messages.HasOne<User>().WithMany().HasForeignKey(entity => entity.AuthorId).OnDelete(DeleteBehavior.Restrict);
        messages.HasOne<Message>().WithMany().HasForeignKey(entity => entity.ReplyToMessageId)
            .OnDelete(DeleteBehavior.Restrict);

        var reactions = modelBuilder.Entity<MessageReaction>();
        reactions.ToTable("MessageReactions");
        reactions.HasKey(entity => new { entity.MessageId, entity.UserId, entity.Emoji });
        reactions.Property(entity => entity.Emoji).HasMaxLength(128).IsRequired();
        reactions.Property(entity => entity.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        reactions.HasIndex(entity => new { entity.MessageId, entity.Emoji });
        reactions.HasOne<Message>().WithMany().HasForeignKey(entity => entity.MessageId)
            .OnDelete(DeleteBehavior.Restrict);
        reactions.HasOne<User>().WithMany().HasForeignKey(entity => entity.UserId).OnDelete(DeleteBehavior.Cascade);

        var eventLog = modelBuilder.Entity<EventLog>();
        eventLog.ToTable("EventLog");
        eventLog.HasKey(entity => entity.EventId);
        eventLog.Property(entity => entity.Type).HasConversion<int>().IsRequired();
        eventLog.Property(entity => entity.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        eventLog.Property(entity => entity.ExpiresAt).HasConversion(nullableUnixMilliseconds);
        eventLog.Property(entity => entity.Payload).HasMaxLength(1_048_576);
        eventLog.HasIndex(entity => new { entity.ScopeId, entity.ScopeSequence }).IsUnique();
        eventLog.HasIndex(entity => new { entity.Type, entity.CreatedAt });
        eventLog.HasIndex(entity => new { entity.ExpiresAt, entity.EventId });
        eventLog.HasOne<Channel>().WithMany().HasForeignKey(entity => entity.ScopeId).OnDelete(DeleteBehavior.Restrict);
        eventLog.HasOne<Message>().WithMany().HasForeignKey(entity => entity.MessageId)
            .OnDelete(DeleteBehavior.Restrict);

        var outbox = modelBuilder.Entity<OutboxEntry>();
        outbox.ToTable("OutboxEntries");
        outbox.HasKey(entity => entity.EventId);
        outbox.Property(entity => entity.NextAttemptAt).HasConversion(unixMilliseconds).IsRequired();
        outbox.HasIndex(entity => entity.NextAttemptAt);
        outbox.HasOne<EventLog>().WithMany().HasForeignKey(entity => entity.EventId).OnDelete(DeleteBehavior.Cascade);

        var overwrites = modelBuilder.Entity<ChannelRoleOverwrite>();
        overwrites.ToTable("ChannelRoleOverwrites");
        overwrites.HasKey(entity => new { entity.ChannelId, entity.RoleId });
        overwrites.Property(entity => entity.AllowMask).HasConversion<long>().IsRequired();
        overwrites.Property(entity => entity.DenyMask).HasConversion<long>().IsRequired();
        overwrites.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
        overwrites.HasOne<Channel>().WithMany().HasForeignKey(entity => entity.ChannelId)
            .OnDelete(DeleteBehavior.Cascade);
        overwrites.HasOne<Role>().WithMany().HasForeignKey(entity => entity.RoleId).OnDelete(DeleteBehavior.Cascade);

        var audit = modelBuilder.Entity<AuditEntry>();
        audit.ToTable("AuditEntries");
        audit.HasKey(entity => entity.Id);
        audit.Property(entity => entity.Action).HasMaxLength(128).IsRequired();
        audit.Property(entity => entity.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        audit.HasIndex(entity => entity.CreatedAt);
        // ActorId retains the acting profile identity independently of the lifetime of its session.

        var receipts = modelBuilder.Entity<MessageCommandReceipt>();
        receipts.ToTable("MessageCommandReceipts");
        receipts.HasKey(entity => new { entity.ActorId, entity.RequestId });
        receipts.Property(entity => entity.Operation).HasMaxLength(32).IsRequired();
        receipts.Property(entity => entity.PayloadHash).HasMaxLength(64).IsRequired();
        receipts.Property(entity => entity.ResultPayload).IsRequired();
        receipts.Property(entity => entity.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        receipts.HasIndex(entity => entity.CreatedAt);
        receipts.HasOne<User>().WithMany().HasForeignKey(entity => entity.ActorId).OnDelete(DeleteBehavior.Cascade);
        receipts.HasOne<Message>().WithMany().HasForeignKey(entity => entity.MessageId)
            .OnDelete(DeleteBehavior.Cascade);

        var reactionReceipts = modelBuilder.Entity<ReactionCommandReceipt>();
        reactionReceipts.ToTable("ReactionCommandReceipts");
        reactionReceipts.HasKey(entity => new { entity.ActorId, entity.RequestId });
        reactionReceipts.Property(entity => entity.Operation).HasMaxLength(32).IsRequired();
        reactionReceipts.Property(entity => entity.Emoji).HasMaxLength(128).IsRequired();
        reactionReceipts.Property(entity => entity.PayloadHash).HasMaxLength(64).IsRequired();
        reactionReceipts.Property(entity => entity.ResultPayload).IsRequired();
        reactionReceipts.Property(entity => entity.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        reactionReceipts.HasIndex(entity => entity.CreatedAt);
        reactionReceipts.HasOne<User>().WithMany().HasForeignKey(entity => entity.ActorId)
            .OnDelete(DeleteBehavior.Cascade);
        reactionReceipts.HasOne<Message>().WithMany().HasForeignKey(entity => entity.MessageId)
            .OnDelete(DeleteBehavior.Cascade);

        var restrictions = modelBuilder.Entity<MediaRestriction>();
        restrictions.HasKey(x => x.Id);
        restrictions.Property(x => x.ExpiresAt).HasConversion(nullableUnixMilliseconds);
        restrictions.Property(x => x.RevokedAt).HasConversion(nullableUnixMilliseconds);
        restrictions.Property(x => x.Reason).HasMaxLength(512);
        restrictions.Property(x => x.Version).IsConcurrencyToken();
        restrictions.HasIndex(x => new { x.ChannelId, x.UserId });
        restrictions.HasIndex(x => x.ExpiresAt);
        restrictions.HasIndex(x => x.RevokedAt);
        restrictions.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        restrictions.HasOne<Channel>().WithMany().HasForeignKey(x => x.ChannelId).OnDelete(DeleteBehavior.Restrict);
    }
}
