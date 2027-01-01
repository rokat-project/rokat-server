using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps durable bot resource state and recovery constraints within the shared server database.</summary>
public sealed partial class RokatDbContext
{
    private List<BotResourceEvent>? _pendingBotResourceEvents;
    private Guid _botResourceTransaction;

    private static readonly string[] BotVisibleChannelProperties =
    [
        nameof(Channel.Name), nameof(Channel.ParentId), nameof(Channel.Position), nameof(Channel.ArchivedAt),
        nameof(Channel.MaxParticipants), nameof(Channel.MicrophoneBitrateKbps)
    ];

    public DbSet<BotCreatedResource> BotCreatedResources => Set<BotCreatedResource>();
    public DbSet<BotResourceReceipt> BotResourceReceipts => Set<BotResourceReceipt>();
    public DbSet<BotResourceEvent> BotResourceEvents => Set<BotResourceEvent>();
    public DbSet<BotSelectedFileGrant> BotSelectedFileGrants => Set<BotSelectedFileGrant>();

    internal IQueryable<BotResourceEvent> BotJournalState =>
        BotResourceEvents.IgnoreQueryFilters().Where(row => row.Sequence == -1);

    /// <summary>Retires one batch and preserves the replay boundary even when the journal becomes empty.</summary>
    public async Task PurgeBotResourceEventsAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var stale = await BotResourceEvents.Where(row => row.OccurredAt < cutoff).OrderBy(row => row.Sequence)
            .Select(row => row.Sequence).Take(1024).ToArrayAsync(ct);
        if (stale.Length == 0) return;

        using var lease = await SqliteWriteGate.EnterAsync(this, ct);
        await using var tx = await Database.BeginTransactionAsync(ct);
        if (Database.IsSqlite())
            await Database.ExecuteSqlRawAsync(BotResourceCommitObserver.JournalRowSql + " ON CONFLICT DO NOTHING", ct);
        else
            await Database.ExecuteSqlRawAsync(BotResourceCommitObserver.LockJournalSql, ct);
        var through = stale[^1];
        await BotJournalState.Where(row => row.ResourceVersion < through)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ResourceVersion, through), ct);
        await BotResourceEvents.Where(row => stale.Contains(row.Sequence)).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void ConfigureBotResources(ModelBuilder model, ValueConverter<DateTimeOffset, long> timestamp)
    {
        var created = model.Entity<BotCreatedResource>();
        created.HasKey(x => new { x.InstallationId, x.ResourceId });
        created.Property(x => x.Kind).HasMaxLength(16);
        created.Property(x => x.CreatedAt).HasConversion(timestamp);
        var receipts = model.Entity<BotResourceReceipt>();
        receipts.HasKey(x => new { x.InstallationId, x.RequestId });
        receipts.Property(x => x.Fingerprint).HasMaxLength(64);
        receipts.Property(x => x.ResultJson).HasColumnType("longtext");
        receipts.Property(x => x.CreatedAt).HasConversion(timestamp);
        receipts.HasIndex(x => x.CreatedAt);
        var events = model.Entity<BotResourceEvent>();
        events.ToTable("BotResourceEvents");
        events.HasKey(x => x.Sequence);
        events.Property(x => x.Sequence).ValueGeneratedOnAdd();
        events.HasQueryFilter(x => x.Sequence > 0);
        events.HasIndex(x => x.EventId).IsUnique();
        events.HasIndex(x => new { x.ScopeId, x.Sequence });
        events.HasIndex(x => x.OccurredAt);
        events.Property(x => x.Category).HasMaxLength(32);
        events.Property(x => x.Change).HasMaxLength(32);
        events.Property(x => x.OccurredAt).HasConversion(timestamp);
        var selected = model.Entity<BotSelectedFileGrant>();
        selected.HasKey(x => x.Id);
        selected.HasIndex(x => new { x.InstallationId, x.InteractionId, x.UploadId }).IsUnique();
        selected.HasIndex(x => x.ExpiresAt);
        selected.Property(x => x.ExpiresAt).HasConversion(timestamp);
    }

    /// <summary>Appends safe change identities in the same database commit as ordinary human and machine resource writes.</summary>
    private List<BotResourceEvent>? CaptureBotResourceEvents()
    {
        if (!ChangeTracker.AutoDetectChangesEnabled) ChangeTracker.DetectChanges();
        List<BotResourceEvent>? captured = null;
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in ChangeTracker.Entries()
                     .Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray())
        {
            var change = entry.State switch
            {
                EntityState.Added => "Created",
                EntityState.Deleted => "Deleted",
                _ => "Updated"
            };
            var value = entry.Entity switch
            {
                Channel x when entry.State != EntityState.Modified ||
                               BotVisibleChannelProperties.Any(name => entry.Property(name).IsModified) =>
                    new BotResourceEvent("channels", x.Id, x.Id, x.Version, change, now),
                Message x => new BotResourceEvent("messages", x.ChannelId, x.Id, x.Version,
                    x.IsDeleted ? "Deleted" : change, now),
                MessageReaction x => new BotResourceEvent("reactions", Guid.Empty, x.MessageId, 0, change, now),
                MessagePoll x => new BotResourceEvent("polls", Guid.Empty, x.MessageId, x.Version, change, now),
                BotInstallation x => new BotResourceEvent("installation", x.Id, x.Id, x.Version, change, now),
                MessagePin x => new BotResourceEvent("pins", x.ChannelId, x.MessageId, 0, change, now),
                ForumPost x => new BotResourceEvent("forums", x.ForumId, x.Id, x.Version, change, now),
                Role x => new BotResourceEvent("roles", Guid.Empty, x.Id, x.Version, change, now),
                UserRole x => new BotResourceEvent("roles", Guid.Empty, x.UserId, 0, "AssignmentChanged", now),
                User x when entry.State != EntityState.Modified ||
                            entry.Property(nameof(User.ProfileVersion)).IsModified =>
                    new BotResourceEvent("members", Guid.Empty, x.Id, x.ProfileVersion, change, now),
                FileObject { State: FileObjectState.Ready } x =>
                    new BotResourceEvent("files", Guid.Empty, x.FileId, 0, "Ready", now),
                MessageAttachment x when entry.State == EntityState.Added =>
                    new BotResourceEvent("files", Guid.Empty, x.AttachmentId, 0, change, now),
                _ => null
            };
            if (value is not null) (captured ??= []).Add(value);
        }

        if (captured is not null) BotResourceEvents.AddRange(captured);
        return captured;
    }

    private EntityEntry<BotResourceEvent>[] GetMariaDbBotResourceEvents() => Database.IsSqlite()
        ? []
        : [.. ChangeTracker.Entries<BotResourceEvent>().Where(entry => entry.State == EntityState.Added)];

    private static void DetachBotResourceEvents(EntityEntry<BotResourceEvent>[] staged)
    {
        foreach (var entry in staged) entry.State = EntityState.Detached;
    }

    private void StageBotResourceEvents(EntityEntry<BotResourceEvent>[] staged)
    {
        if (staged.Length == 0) return;
        var transaction = Database.CurrentTransaction!.TransactionId;
        if (_botResourceTransaction != transaction)
        {
            _botResourceTransaction = transaction;
            _pendingBotResourceEvents = [];
        }

        foreach (var entry in staged) _pendingBotResourceEvents!.Add(entry.Entity);
    }

    private void RestoreBotResourceEventsAfterFailure(EntityEntry<BotResourceEvent>[] staged,
        List<BotResourceEvent>? captured)
    {
        foreach (var entry in staged)
            if (captured?.Contains(entry.Entity) != true) entry.State = EntityState.Added;
        if (captured is null) return;
        foreach (var entry in captured) Entry(entry).State = EntityState.Detached;
    }

    internal List<BotResourceEvent>? PendingBotResourceEventsFor(Guid transaction) =>
        transaction == _botResourceTransaction ? _pendingBotResourceEvents : null;

    internal void ClearBotResourceEventsFor(Guid transaction)
    {
        if (transaction == _botResourceTransaction) _pendingBotResourceEvents = null;
    }
}
