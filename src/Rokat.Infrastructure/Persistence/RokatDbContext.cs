using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Media;
using Rokat.Domain.Network;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps durable Rokat state to SQLite and MariaDB with provider-independent credential and relationship rules.</summary>
public sealed partial class RokatDbContext(
    DbContextOptions<RokatDbContext> options,
    PresenceChangeJournal? presenceChanges = null,
    ForumLimits? forumLimits = null) : DbContext(options)
{
    public ForumLimits ForumLimits { get; } = forumLimits ?? new ForumLimits();
    private PresenceCommitObserver? _presence;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(DatabaseTimingInterceptor.Instance, DatabaseConnectionTimingInterceptor.Instance,
            DatabaseTransactionTimingInterceptor.Instance, SqliteReadSnapshotTransactionInterceptor.Instance,
            BotResourceCommitObserver.Instance);
        if (presenceChanges is null) return;

        _presence = new PresenceCommitObserver(this, presenceChanges);
        optionsBuilder.AddInterceptors(_presence);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        // Initialize the context and its commit observer before collecting tracked changes.
        _ = Database.ProviderName;
        var captured = CaptureBotResourceEvents();
        var staged = GetMariaDbBotResourceEvents();
        IDbContextTransaction? transaction = null;
        try
        {
            if (staged.Length > 0 && Database.CurrentTransaction is null) transaction = Database.BeginTransaction();

            _presence?.Saving();
            DetachBotResourceEvents(staged);
            var count = base.SaveChanges(transaction is null && acceptAllChangesOnSuccess);
            StageBotResourceEvents(staged);
            _presence?.Saved();
            if (transaction is null) return count + staged.Length;

            transaction.Commit();
            if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
            return count + staged.Length;
        }
        catch
        {
            _presence?.SaveFailed();
            RestoreBotResourceEventsAfterFailure(staged, captured);
            throw;
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        _ = Database.ProviderName;
        var captured = CaptureBotResourceEvents();
        var staged = GetMariaDbBotResourceEvents();
        IDbContextTransaction? transaction = null;
        try
        {
            if (staged.Length > 0 && Database.CurrentTransaction is null)
                transaction = await Database.BeginTransactionAsync(cancellationToken);

            _presence?.Saving();
            DetachBotResourceEvents(staged);
            var count = await base.SaveChangesAsync(transaction is null && acceptAllChangesOnSuccess, cancellationToken);
            StageBotResourceEvents(staged);
            _presence?.Saved();
            if (transaction is null) return count + staged.Length;

            await transaction.CommitAsync(cancellationToken);
            if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
            return count + staged.Length;
        }
        catch
        {
            _presence?.SaveFailed();
            RestoreBotResourceEventsAfterFailure(staged, captured);
            throw;
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
        }
    }

    /// <summary>Stages an atomic direct-SQL heartbeat for publication after its enclosing transaction commits.</summary>
    public void NotifyProfileActivityChanged(Guid userId)
    {
        _ = Database.ProviderName;
        _presence?.ProfileActivity(userId);
    }

    public DbSet<ServerSettings> ServerSettings => Set<ServerSettings>();
    public DbSet<NetworkSettings> NetworkSettings => Set<NetworkSettings>();
    internal DbSet<ProfileDecorationExpiration> ProfileDecorationExpirations => Set<ProfileDecorationExpiration>();
    public DbSet<ServerInstallationOutbox> ServerInstallationOutbox => Set<ServerInstallationOutbox>();
    public DbSet<NewsActivity> NewsActivities => Set<NewsActivity>();
    public DbSet<NewsChannelSetting> NewsChannelSettings => Set<NewsChannelSetting>();
    public DbSet<ServerBannerOriginal> ServerBannerOriginals => Set<ServerBannerOriginal>();
    public DbSet<ServerCoverOriginal> ServerCoverOriginals => Set<ServerCoverOriginal>();
    public DbSet<User> Users => Set<User>();
    public DbSet<ProfileCredential> ProfileCredentials => Set<ProfileCredential>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<UserDevice> UserDevices => Set<UserDevice>();
    public DbSet<TrackedConnectionLink> ConnectionLinks => Set<TrackedConnectionLink>();
    public DbSet<ConnectionLinkUse> ConnectionLinkUses => Set<ConnectionLinkUse>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<Channel> Channels => Set<Channel>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<MessagePoll> MessagePolls => Set<MessagePoll>();
    public DbSet<PollOption> PollOptions => Set<PollOption>();
    public DbSet<PollBallot> PollBallots => Set<PollBallot>();
    public DbSet<PollSelection> PollSelections => Set<PollSelection>();
    public DbSet<MessagePin> MessagePins => Set<MessagePin>();
    public DbSet<ChatFeatureReceipt> ChatFeatureReceipts => Set<ChatFeatureReceipt>();
    public DbSet<MessageReaction> MessageReactions => Set<MessageReaction>();
    public DbSet<EventLog> EventLog => Set<EventLog>();
    public DbSet<OutboxEntry> OutboxEntries => Set<OutboxEntry>();
    public DbSet<ChannelRoleOverwrite> ChannelRoleOverwrites => Set<ChannelRoleOverwrite>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<MessageCommandReceipt> MessageCommandReceipts => Set<MessageCommandReceipt>();
    public DbSet<ReactionCommandReceipt> ReactionCommandReceipts => Set<ReactionCommandReceipt>();
    public DbSet<MediaRestriction> MediaRestrictions => Set<MediaRestriction>();
    public DbSet<BanRule> BanRules => Set<BanRule>();
    public DbSet<BanFingerprint> BanFingerprints => Set<BanFingerprint>();
    public DbSet<HwidComponent> HwidComponents => Set<HwidComponent>();
    public DbSet<SessionFingerprint> SessionFingerprints => Set<SessionFingerprint>();
    public DbSet<SessionFingerprintComponent> SessionFingerprintComponents => Set<SessionFingerprintComponent>();
    public DbSet<ProfileDevice> ProfileDevices => Set<ProfileDevice>();
    public DbSet<BanCommandReceipt> BanCommandReceipts => Set<BanCommandReceipt>();
    public DbSet<BanCommandLock> BanCommandLocks => Set<BanCommandLock>();
    public DbSet<ProfileKickReceipt> ProfileKickReceipts => Set<ProfileKickReceipt>();
    public DbSet<FileObject> FileObjects => Set<FileObject>();
    public DbSet<FileUpload> FileUploads => Set<FileUpload>();
    public DbSet<FileFolder> FileFolders => Set<FileFolder>();
    public DbSet<CatalogFile> CatalogFiles => Set<CatalogFile>();
    public DbSet<CatalogPublicationReceipt> CatalogPublicationReceipts => Set<CatalogPublicationReceipt>();
    public DbSet<MessageAttachment> MessageAttachments => Set<MessageAttachment>();
    public DbSet<FileStorageSettings> FileStorageSettings => Set<FileStorageSettings>();
    public DbSet<DirectMessageInbox> DirectMessageInboxes => Set<DirectMessageInbox>();
    public DbSet<DirectMessageOneTimePreKey> DirectMessageOneTimePreKeys => Set<DirectMessageOneTimePreKey>();
    public DbSet<DirectMessageBlock> DirectMessageBlocks => Set<DirectMessageBlock>();
    public DbSet<DirectMessageEnvelope> DirectMessageEnvelopes => Set<DirectMessageEnvelope>();
    public DbSet<DirectMessagePreKeyClaim> DirectMessagePreKeyClaims => Set<DirectMessagePreKeyClaim>();
    public DbSet<DirectMessageQueueBudget> DirectMessageQueueBudgets => Set<DirectMessageQueueBudget>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var isSqlite = Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;
        ServerSettingsModelConfiguration.ConfigureServerSettings(modelBuilder);
        NetworkModelConfiguration.ConfigureNetwork(modelBuilder);

        var unixMilliseconds = new ValueConverter<DateTimeOffset, long>(
            value => value.ToUniversalTime().ToUnixTimeMilliseconds(),
            value => DateTimeOffset.FromUnixTimeMilliseconds(value));
        var nullableUnixMilliseconds = new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.ToUniversalTime().ToUnixTimeMilliseconds() : null,
            value => value.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null);

        ConfigureChatFeatures(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);
        ConfigureNews(modelBuilder, unixMilliseconds);
        ConfigureForums(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);
        ConfigureAutoMod(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);
        ConfigureBots(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);
        ConfigureBotInteractions(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);
        ConfigureBotResources(modelBuilder, unixMilliseconds);
        ConfigureBotMediaOperations(modelBuilder, unixMilliseconds);
        ConfigureIncomingWebhooks(modelBuilder, unixMilliseconds);
        ConfigureMediaReceipts(modelBuilder, unixMilliseconds);
        AuthenticationModelConfiguration.ConfigureAuthentication(modelBuilder, unixMilliseconds,
            nullableUnixMilliseconds);
        ProfileSyncModelConfiguration.ConfigureProfileSync(modelBuilder);
        ConfigureDirectMessages(modelBuilder, unixMilliseconds, isSqlite);

        ChannelModelConfiguration.ConfigureChannels(modelBuilder, nullableUnixMilliseconds, unixMilliseconds, isSqlite);
        BanModelConfiguration.ConfigureBansAndDevices(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);

        FileStorageModelConfiguration.ConfigureFileStorage(modelBuilder, unixMilliseconds, nullableUnixMilliseconds);
        ConfigureFileOrphans(modelBuilder, unixMilliseconds);
        if (!isSqlite) ConfigureMariaDbModel(modelBuilder);
    }

    private static void ConfigureMariaDbModel(ModelBuilder modelBuilder)
    {
        // Preserve SQLite's exact token/name comparisons, including case and trailing spaces.
        modelBuilder.HasCharSet("utf8mb4").UseCollation("utf8mb4_nopad_bin");
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
            foreach (var property in entity.GetProperties())
                if ((Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(Guid))
                    modelBuilder.Entity(entity.ClrType).Property(property.Name)
                        .HasColumnType("char(36)").HasCharSet("ascii").UseCollation("ascii_bin");
    }
}
