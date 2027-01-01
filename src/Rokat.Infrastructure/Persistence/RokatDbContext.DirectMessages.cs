using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps direct-message public keys, blocks and short-lived encrypted delivery envelopes.</summary>
public sealed partial class RokatDbContext
{
    /// <summary>Retires just one installation inside the transaction that revokes its sessions.</summary>
    public async Task RevokeDirectMessageDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken,
        DateTimeOffset? revokedAt = null)
    {
        var inbox = await DirectMessageInboxes.SingleOrDefaultAsync(
            item => item.UserId == userId && item.DeviceId == deviceId, cancellationToken);
        if (inbox is null) return;
        await RetireDirectMessageInboxAsync(inbox.InboxId, revokedAt ?? DateTimeOffset.UtcNow, cancellationToken);
        DirectMessageInboxes.Remove(inbox);
    }

    internal async Task RetireDirectMessageInboxAsync(Guid inboxId, DateTimeOffset now, CancellationToken token)
    {
        await DirectMessageOneTimePreKeys.Where(row => row.InboxId == inboxId).ExecuteDeleteAsync(token);
        await DirectMessagePreKeyClaims.Where(row => row.OwnerInboxId == inboxId || row.RequesterInboxId == inboxId)
            .ExecuteDeleteAsync(token);
        var pending = await DirectMessageEnvelopes
            .Where(item => item.RecipientInboxId == inboxId && item.RemovedAt == null).ToArrayAsync(token);
        foreach (var copy in pending) copy.Reject(now);
    }

    private static void ConfigureDirectMessages(ModelBuilder modelBuilder, ValueConverter<DateTimeOffset, long> time,
        bool isSqlite)
    {
        var inboxes = modelBuilder.Entity<DirectMessageInbox>();
        inboxes.ToTable("DirectMessageInboxes");
        inboxes.HasKey(x => new { x.UserId, x.DeviceId });
        inboxes.HasIndex(x => x.InboxId).IsUnique();
        inboxes.Property(x => x.ProfilePublicKey).HasMaxLength(256).IsRequired();
        inboxes.Property(x => x.DeviceSignature).HasMaxLength(128).IsRequired();
        inboxes.Property(x => x.InboxId).IsRequired();
        inboxes.Property(x => x.Generation).IsConcurrencyToken();
        inboxes.Property(x => x.Curve25519IdentityKey).HasMaxLength(128).IsRequired();
        inboxes.Property(x => x.Ed25519IdentityKey).HasMaxLength(128).IsRequired();
        inboxes.Property(x => x.FallbackKeyId).HasMaxLength(64).IsRequired();
        inboxes.Property(x => x.FallbackPublicKey).HasMaxLength(128).IsRequired();
        inboxes.Property(x => x.FallbackSignature).HasMaxLength(256).IsRequired();
        inboxes.Property(x => x.UpdatedAt).HasConversion(time).IsRequired();
        inboxes.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var prekeys = modelBuilder.Entity<DirectMessageOneTimePreKey>();
        prekeys.ToTable("DirectMessageOneTimePreKeys");
        prekeys.HasKey(x => new { x.InboxId, x.KeyId });
        prekeys.Property(x => x.KeyId).HasMaxLength(64).IsRequired();
        prekeys.Property(x => x.PublicKey).HasMaxLength(128).IsRequired();
        prekeys.Property(x => x.Signature).HasMaxLength(256).IsRequired();
        prekeys.Property(x => x.PublishedAt).HasConversion(time).IsRequired();
        prekeys.HasIndex(x => new { x.InboxId, x.ClaimedByUserId, x.PublishedAt })
            .HasDatabaseName("IX_DirectMessageOneTimePreKeys_Available");
        prekeys.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var claims = modelBuilder.Entity<DirectMessagePreKeyClaim>();
        claims.ToTable("DirectMessagePreKeyClaims");
        claims.HasKey(x => new { x.RequesterInboxId, x.RequestId });
        claims.Property(x => x.KeyId).HasMaxLength(64).IsRequired();
        claims.Property(x => x.PublicKey).HasMaxLength(128).IsRequired();
        claims.Property(x => x.Signature).HasMaxLength(256).IsRequired();
        claims.Property(x => x.Curve25519IdentityKey).HasMaxLength(128).IsRequired();
        claims.Property(x => x.Ed25519IdentityKey).HasMaxLength(128).IsRequired();
        claims.Property(x => x.CreatedAt).HasConversion(time).IsRequired();
        claims.HasIndex(x => x.CreatedAt);
        claims.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        claims.HasOne<User>().WithMany().HasForeignKey(x => x.RequesterUserId).OnDelete(DeleteBehavior.Cascade);

        var blocks = modelBuilder.Entity<DirectMessageBlock>();
        blocks.ToTable("DirectMessageBlocks");
        blocks.HasKey(x => new { x.OwnerUserId, x.BlockedUserId });
        blocks.Property(x => x.CreatedAt).HasConversion(time).IsRequired();
        blocks.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId)
            .OnDelete(DeleteBehavior.Cascade);
        blocks.HasOne<User>().WithMany().HasForeignKey(x => x.BlockedUserId)
            .OnDelete(DeleteBehavior.Cascade);

        var envelopes = modelBuilder.Entity<DirectMessageEnvelope>();
        envelopes.ToTable("DirectMessageEnvelopes");
        envelopes.HasKey(x => new { x.RecipientInboxId, x.SenderUserId, x.EnvelopeId });
        envelopes.Property(x => x.SessionId).HasMaxLength(128).IsRequired();
        var ciphertext = envelopes.Property(x => x.Ciphertext);
        if (!isSqlite) ciphertext.HasColumnType("mediumtext");
        envelopes.Property(x => x.PayloadHash).HasMaxLength(64).IsRequired();
        envelopes.Property(x => x.SenderCurve25519IdentityKey).HasMaxLength(128).IsRequired();
        envelopes.Property(x => x.SenderEd25519IdentityKey).HasMaxLength(128).IsRequired();
        envelopes.Property(x => x.PayloadCharacters).IsRequired();
        envelopes.Property(x => x.AcceptedAt).HasConversion(time).IsRequired();
        envelopes.Property(x => x.ExpiresAt).HasConversion(time).IsRequired();
        envelopes.Property(x => x.DeliveredAt).HasConversion(new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.ToUniversalTime().ToUnixTimeMilliseconds() : null,
            value => value.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null));
        envelopes.Property(x => x.RemovedAt).HasConversion(new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.ToUniversalTime().ToUnixTimeMilliseconds() : null,
            value => value.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null));
        envelopes.Property(x => x.RejectedAt).HasConversion(new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.ToUniversalTime().ToUnixTimeMilliseconds() : null,
            value => value.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null));
        envelopes.HasIndex(x => new { x.RecipientInboxId, x.RecipientGeneration, x.Sequence })
            .HasDatabaseName("IX_DirectMessageEnvelopes_RecipientSequence");
        envelopes.HasIndex(x => new
        { x.RecipientInboxId, x.RecipientGeneration, x.RemovedAt, x.ExpiresAt, x.PayloadCharacters })
            .HasDatabaseName("IX_DirectMessageEnvelopes_RecipientBudget");
        envelopes.HasIndex(x => x.ExpiresAt);
        envelopes.HasIndex(x => new { x.RemovedAt, x.ExpiresAt, x.PayloadCharacters })
            .HasDatabaseName("IX_DirectMessageEnvelopes_ActiveBudget");
        envelopes.HasIndex(x => new { x.SenderUserId, x.EnvelopeId });
        envelopes.HasOne<User>().WithMany().HasForeignKey(x => x.ConversationUserId).OnDelete(DeleteBehavior.Cascade);
        envelopes.HasOne<User>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Cascade);
        envelopes.HasOne<User>().WithMany().HasForeignKey(x => x.SenderUserId).OnDelete(DeleteBehavior.Cascade);

        var queueBudget = modelBuilder.Entity<DirectMessageQueueBudget>();
        queueBudget.ToTable("DirectMessageQueueBudgets");
        queueBudget.HasKey(x => x.Id);
        queueBudget.Property(x => x.Id).ValueGeneratedNever();
        queueBudget.Property(x => x.Version).IsConcurrencyToken();
        queueBudget.HasData(new { Id = (long)DirectMessageQueueBudget.SingletonId, Version = 0L });
    }
}
