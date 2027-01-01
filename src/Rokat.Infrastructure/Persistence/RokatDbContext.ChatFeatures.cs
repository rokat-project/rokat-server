using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Channels;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps polls, ballots, message pins and their command receipts.</summary>
public sealed partial class RokatDbContext
{
    private static void ConfigureChatFeatures(ModelBuilder modelBuilder,
        ValueConverter<DateTimeOffset, long> time, ValueConverter<DateTimeOffset?, long?> nullableTime)
    {
        modelBuilder.Entity<Message>().Property(x => x.Kind).HasConversion<int>().HasDefaultValue(MessageKind.Text);
        var polls = modelBuilder.Entity<MessagePoll>();
        polls.ToTable("MessagePolls");
        polls.HasKey(x => x.MessageId);
        polls.Property(x => x.Question).HasMaxLength(1000).IsRequired();
        polls.Property(x => x.ClosesAt).HasConversion(nullableTime);
        polls.Property(x => x.ClosedAt).HasConversion(nullableTime);
        polls.Property(x => x.Version).IsConcurrencyToken();
        polls.HasIndex(x => new { x.ClosedAt, x.ClosesAt });
        polls.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        var options = modelBuilder.Entity<PollOption>();
        options.ToTable("PollOptions");
        options.HasKey(x => x.Id);
        options.Property(x => x.Text).HasMaxLength(200).IsRequired();
        options.HasIndex(x => new { x.MessageId, x.Position }).IsUnique();
        options.HasOne<MessagePoll>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        var ballots = modelBuilder.Entity<PollBallot>();
        ballots.ToTable("PollBallots");
        ballots.HasKey(x => new { x.MessageId, x.UserId });
        ballots.Property(x => x.Version).IsConcurrencyToken();
        ballots.HasOne<MessagePoll>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        var selections = modelBuilder.Entity<PollSelection>();
        selections.ToTable("PollSelections");
        selections.HasKey(x => new { x.MessageId, x.UserId, x.OptionId });
        selections.HasOne<PollBallot>().WithMany().HasForeignKey(x => new { x.MessageId, x.UserId })
            .OnDelete(DeleteBehavior.Cascade);
        selections.HasOne<PollOption>().WithMany().HasForeignKey(x => x.OptionId).OnDelete(DeleteBehavior.Cascade);
        selections.HasIndex(x => new { x.MessageId, x.OptionId });
        var pins = modelBuilder.Entity<MessagePin>();
        pins.ToTable("MessagePins");
        pins.HasKey(x => new { x.ChannelId, x.MessageId });
        pins.Property(x => x.PinnedAt).HasConversion(time);
        pins.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        var receipts = modelBuilder.Entity<ChatFeatureReceipt>();
        receipts.ToTable("ChatFeatureReceipts");
        receipts.HasKey(x => new { x.ActorId, x.RequestId });
        receipts.Property(x => x.Operation).HasMaxLength(32).IsRequired();
        receipts.Property(x => x.PayloadHash).HasMaxLength(64).IsRequired();
        receipts.Property(x => x.CreatedAt).HasConversion(time).IsRequired();
        receipts.HasIndex(x => x.CreatedAt);
        receipts.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
    }
}
