using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Exposes tracked public changes only after their database save or enclosing transaction commits.</summary>
internal sealed class PresenceCommitObserver(RokatDbContext database, PresenceChangeJournal journal)
    : DbTransactionInterceptor
{
    private PresenceChangeSet _pending = new();
    private Guid? _pendingTransactionId;
    private PresenceChangeSet? _saving;

    public void Saving()
    {
        EnsureTransaction();
        if (!database.ChangeTracker.AutoDetectChangesEnabled) database.ChangeTracker.DetectChanges();
        _saving = new PresenceChangeSet();
        foreach (var entry in database.ChangeTracker.Entries().Where(entry =>
                     entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
            switch (entry.Entity)
            {
                case BotInstallation installation:
                    if (Changed(entry, nameof(BotInstallation.ManifestHash), nameof(BotInstallation.ProposedManifestHash)))
                        _saving.BotUpdates();
                    if (ProposalChanged(entry, installation)) _saving.BotProposals();
                    break;
                case BotResourceEvent when entry.State == EntityState.Added:
                case BotInteractionEvent when entry.State == EntityState.Added:
                case BotCredential when Changed(entry, nameof(BotCredential.RevokedAt)):
                case BotSession when Changed(entry, nameof(BotSession.RevokedAt)):
                case MediaRestriction:
                    _saving.BotUpdates();
                    break;
                case OutboxEntry when entry.State == EntityState.Added:
                    _saving.TextEvents();
                    break;
                case User user:
                    _saving.Profile(user.Id);
                    if (Changed(entry, nameof(User.DisplayName), nameof(User.AvatarVersion),
                            nameof(User.AvatarStorageKey))) _saving.Voice();
                    break;
                case Role:
                    if (Changed(entry, nameof(Role.Name), nameof(Role.Position), nameof(Role.PermissionMask)))
                        _saving.Profiles();
                    if (Changed(entry, nameof(Role.PermissionMask), nameof(Role.Position))) _saving.Voice();
                    break;
                case UserRole assignment:
                    _saving.Profile(assignment.UserId);
                    _saving.Voice();
                    break;
                case ChannelRoleOverwrite overwrite:
                    _saving.Channel(overwrite.ChannelId);
                    _saving.BotUpdates();
                    break;
                case Channel { Type: ChannelType.Voice } channel:
                    if (Changed(entry, nameof(Channel.ArchivedAt), nameof(Channel.MaxParticipants),
                            nameof(Channel.MicrophoneBitrateKbps)))
                        _saving.Channel(channel.Id);
                    break;
                case AuthSession:
                    if (Changed(entry, nameof(AuthSession.RevokedAt), nameof(AuthSession.AccessExpiresAt)))
                        _saving.Voice();
                    break;
                case ServerSettings:
                    if (Changed(entry, nameof(ServerSettings.MaximumMicrophoneBitrateKbps))) _saving.Voice();
                    break;
            }
    }

    public void Saved()
    {
        if (_saving is not null) _pending.Merge(_saving);
        _saving = null;
        if (database.Database.CurrentTransaction is null) Flush();
    }

    public void SaveFailed()
    {
        _saving = null;
    }

    public void ProfileActivity(Guid userId)
    {
        EnsureTransaction();
        _pending.Profile(userId);
        if (database.Database.CurrentTransaction is null) Flush();
    }

    private static bool ProposalChanged(EntityEntry entry, BotInstallation installation)
    {
        var previous = entry.State == EntityState.Added ? null :
            entry.Property(nameof(BotInstallation.ProposedManifestHash)).OriginalValue as string;
        var current = entry.State == EntityState.Deleted || installation.State == BotInstallationState.Deleted
            ? null : installation.ProposedManifestHash;
        return previous != current;
    }

    private static bool Changed(EntityEntry entry, params string[] properties)
    {
        return entry.State != EntityState.Modified || properties.Any(property => entry.Property(property).IsModified);
    }

    private void EnsureTransaction()
    {
        var transactionId = database.Database.CurrentTransaction?.TransactionId;
        // Disposal also rolls back at the provider boundary without an EF rollback callback.
        if (_pendingTransactionId == transactionId) return;
        _pending = new PresenceChangeSet();
        _pendingTransactionId = transactionId;
    }

    private void Committed(Guid transactionId)
    {
        if (_pendingTransactionId is not null && _pendingTransactionId != transactionId) return;
        if (_saving is not null) _pending.Merge(_saving);
        Flush();
    }

    private void Flush()
    {
        journal.Commit(_pending);
        _pending = new PresenceChangeSet();
        _saving = null;
        _pendingTransactionId = null;
    }

    private void RolledBack(Guid transactionId)
    {
        if (_pendingTransactionId != transactionId) return;
        _pending = new PresenceChangeSet();
        _saving = null;
        _pendingTransactionId = null;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        Committed(eventData.TransactionId);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Committed(eventData.TransactionId);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RolledBack(eventData.TransactionId);
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        RolledBack(eventData.TransactionId);
        return Task.CompletedTask;
    }
}
