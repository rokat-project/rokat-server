using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Moderation;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps bounded moderation rules, durable decisions, receipts and member timeouts.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<AutoModRule> AutoModRules => Set<AutoModRule>();
    public DbSet<AutoModEvent> AutoModEvents => Set<AutoModEvent>();
    public DbSet<AutoModReceipt> AutoModReceipts => Set<AutoModReceipt>();
    public DbSet<MemberTimeout> MemberTimeouts => Set<MemberTimeout>();
    public DbSet<AutoModSettings> AutoModSettings => Set<AutoModSettings>();
    public DbSet<AutoModDelivery> AutoModDeliveries => Set<AutoModDelivery>();

    private static void ConfigureAutoMod(ModelBuilder model, ValueConverter<DateTimeOffset, long> time,
        ValueConverter<DateTimeOffset?, long?> nullableTime)
    {
        var rules = model.Entity<AutoModRule>();
        rules.HasKey(x => x.Id);
        rules.Property(x => x.Version).IsConcurrencyToken();
        rules.Property(x => x.Name).HasMaxLength(200);
        rules.Property(x => x.CreatedAt).HasConversion(time);
        rules.Property(x => x.UpdatedAt).HasConversion(time);
        rules.HasIndex(x => x.Trigger);
        var events = model.Entity<AutoModEvent>();
        events.HasKey(x => x.Id);
        events.Property(x => x.Version).IsConcurrencyToken();
        events.Property(x => x.CreatedAt).HasConversion(time);
        events.Property(x => x.EventType).HasMaxLength(40);
        events.HasIndex(x => new { x.CreatedAt, x.Id });
        events.HasIndex(x => new { x.UserId, x.CreatedAt });
        var receipts = model.Entity<AutoModReceipt>();
        receipts.HasKey(x => new { x.ActorId, x.RequestId });
        receipts.Property(x => x.Operation).HasMaxLength(40);
        receipts.Property(x => x.PayloadHash).HasMaxLength(64);
        receipts.Property(x => x.CreatedAt).HasConversion(time);
        receipts.HasIndex(x => x.CreatedAt);
        var timeouts = model.Entity<MemberTimeout>();
        timeouts.HasKey(x => x.UserId);
        timeouts.Property(x => x.Version).IsConcurrencyToken();
        timeouts.Property(x => x.ExpiresAt).HasConversion(nullableTime);
        timeouts.Property(x => x.EndedAt).HasConversion(nullableTime);
        timeouts.HasIndex(x => x.ExpiresAt);
        timeouts.HasIndex(x => x.EndedAt);
        timeouts.Property(x => x.Reason).HasMaxLength(512);
        timeouts.Property(x => x.Source).HasMaxLength(40);
        model.Entity<AutoModSettings>().HasKey(x => x.Id);
        model.Entity<AutoModSettings>().Property(x => x.Enabled).HasDefaultValue(true);
        model.Entity<AutoModSettings>().Property(x => x.Version).IsConcurrencyToken();
        var deliveries = model.Entity<AutoModDelivery>();
        deliveries.HasKey(x => x.Id);
        deliveries.Property(x => x.Kind).HasMaxLength(40);
        deliveries.Property(x => x.CreatedAt).HasConversion(time);
        deliveries.Property(x => x.CompletedAt).HasConversion(nullableTime);
        deliveries.Property(x => x.ExpiredAt).HasConversion(nullableTime);
        deliveries.Property(x => x.Generation).IsConcurrencyToken().HasDefaultValue(1L);
        deliveries.Property(x => x.NextAttemptAt).HasConversion(time);
        deliveries.HasIndex(x => x.PendingTimeoutUserId).IsUnique();
        deliveries.HasIndex(x => new { x.CompletedAt, x.NextAttemptAt });
        deliveries.HasIndex(x => new { x.CompletedAt, x.CreatedAt });
    }
}
