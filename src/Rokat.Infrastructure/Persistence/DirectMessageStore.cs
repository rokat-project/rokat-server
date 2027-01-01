using System.Buffers;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Applies private-message eligibility, key publication and payload retention in database transactions.</summary>
public sealed class DirectMessageStore(RokatDbContext database, TimeProvider? timeProvider = null,
    IRealtimeConnectionRegistry? realtime = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private const int MaximumPendingPerInbox = 500;
    private const long MaximumPendingCharactersPerInbox = 20_000_000;
    private const int MaximumPublishedPrekeys = 64;
    private const int MaximumRememberedPrekeys = 16_384;
    private const int MaximumClaimsPerProfile = 4096;
    private const int MaximumClaims = 100_000;

    /// <summary>Checks the shared human-profile and symmetric block rule for addressed communication.</summary>
    public async Task<bool> CanExchangeDirectMessagesAsync(Guid firstUserId, Guid secondUserId,
        CancellationToken cancellationToken = default)
    {
        return firstUserId != secondUserId && await HumanUsers(database).AnyAsync(first =>
            first.Id == firstUserId && HumanUsers(database).Any(second => second.Id == secondUserId) &&
            !database.DirectMessageBlocks.Any(row =>
                row.OwnerUserId == firstUserId && row.BlockedUserId == secondUserId ||
                row.OwnerUserId == secondUserId && row.BlockedUserId == firstUserId), cancellationToken);
    }

    public async Task<DirectMessageInboxDto> PublishKeysAsync(SessionPrincipal principal,
        PublishDirectMessageKeysRequest request, CancellationToken token)
    {
        var user = principal.UserId;
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        var session = await SessionMutationAccess.RequireAsync(database, principal, _clock, token);
        if (session.DeviceId is not { } deviceId || !await IsHumanAsync(user, token)) throw Forbidden();
        var device = await database.UserDevices.AsNoTracking().SingleOrDefaultAsync(
            row => row.UserId == user && row.Id == deviceId && row.RevokedAt == null, token);
        if (device is null || device.ProfileIdentityPublicKey != request.ProfilePublicKey) throw Forbidden();
        var now = _clock.GetUtcNow();
        var inbox = await database.DirectMessageInboxes.SingleOrDefaultAsync(
            row => row.UserId == user && row.DeviceId == deviceId, token);
        if (inbox?.InboxId != request.InboxId &&
            await database.DirectMessageInboxes.AnyAsync(row => row.InboxId == request.InboxId, token))
            throw Conflict();
        if (inbox is null)
        {
            if (!request.Activate || request.ExpectedGeneration != 0) throw Conflict();
            inbox = new DirectMessageInbox(user, request.InboxId, 1, request.Identity.Curve25519IdentityKey,
                request.Identity.Ed25519IdentityKey, request.FallbackKey.KeyId, request.FallbackKey.PublicKey,
                request.FallbackKey.Signature, now, deviceId, request.ProfilePublicKey, request.DeviceSignature);
            database.DirectMessageInboxes.Add(inbox);
        }
        else if (inbox.InboxId == request.InboxId)
        {
            if (request.Activate)
            {
                if (!HasSameBundle(inbox, request) || (inbox.Generation != request.ExpectedGeneration &&
                                                       inbox.Generation - 1 != request.ExpectedGeneration))
                    throw Conflict();
            }
            else
            {
                if (inbox.Generation != request.ExpectedGeneration || Identity(inbox) != request.Identity)
                    throw Conflict();
                inbox.Publish(request.InboxId, request.Identity.Curve25519IdentityKey,
                    request.Identity.Ed25519IdentityKey,
                    request.FallbackKey.KeyId, request.FallbackKey.PublicKey, request.FallbackKey.Signature, false,
                    now, request.DeviceSignature);
            }
        }
        else
        {
            if (!request.Activate || inbox.Generation != request.ExpectedGeneration) throw Conflict();
            await database.RetireDirectMessageInboxAsync(inbox.InboxId, now, token);
            inbox.Publish(request.InboxId, request.Identity.Curve25519IdentityKey, request.Identity.Ed25519IdentityKey,
                request.FallbackKey.KeyId, request.FallbackKey.PublicKey, request.FallbackKey.Signature, true, now,
                request.DeviceSignature);
        }

        await AddPrekeysAsync(user, inbox.InboxId, request.OneTimeKeys, now, token);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return new DirectMessageInboxDto(inbox.InboxId, inbox.Generation);
    }

    public async Task<DirectMessagePeerDto> GetPeerAsync(Guid actor, Guid peer,
        Func<Guid, Guid, long, bool> isOnline, CancellationToken token)
    {
        if (!await IsHumanAsync(actor, token) || !await IsHumanAsync(peer, token)) throw Forbidden();
        var user = await database.Users.AsNoTracking().SingleAsync(row => row.Id == peer, token);
        var directory = await (
            from inbox in database.DirectMessageInboxes.AsNoTracking()
            join device in database.UserDevices.AsNoTracking() on inbox.DeviceId equals device.Id
            where inbox.UserId == peer && device.UserId == peer && device.RevokedAt == null
            orderby device.CreatedAt, device.Id
            select new { Inbox = inbox, device.Name }).ToArrayAsync(token);
        var blocked = actor != peer && await database.DirectMessageBlocks.AsNoTracking().AnyAsync(
            row => row.OwnerUserId == actor && row.BlockedUserId == peer, token);
        return new DirectMessagePeerDto(peer, user.DisplayName, blocked, (DirectMessageDeviceDto[])[.. directory.Select(item =>
            new DirectMessageDeviceDto(item.Inbox.InboxId, item.Inbox.DeviceId, item.Name, Identity(item.Inbox),
                item.Inbox.Generation, isOnline(peer, item.Inbox.InboxId, item.Inbox.Generation),
                item.Inbox.ProfilePublicKey, item.Inbox.DeviceSignature))]);
    }

    public async Task<DirectMessageInbox> WatchAsync(SessionPrincipal principal, Guid inboxId,
        Func<DirectMessageInbox, DateTimeOffset, Action<bool>> prepareRegistration, CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        var session = await SessionMutationAccess.RequireAsync(database, principal, _clock, token);
        var inbox = await CurrentInboxAsync(principal, inboxId, token);
        // Prepare while holding the profile lock so inbox rotation can invalidate a pending registration.
        var completeRegistration = prepareRegistration(inbox, session.AccessExpiresAt);
        var committed = false;
        try
        {
            await transaction.CommitAsync(token);
            committed = true;
        }
        finally
        {
            completeRegistration(committed);
        }
        return inbox;
    }

    public async Task<(DirectMessageInbox Sender, DirectMessageInbox Peer, Guid[] Sessions)> AuthorizePeerSignalAsync(
        SessionPrincipal principal, Guid inboxId, Guid peer, Guid peerInboxId, long generation,
        IReadOnlyList<Guid> watchingSessions, CancellationToken token,
        Func<DirectMessageInbox, DirectMessageInbox, Guid[], Action<bool>?>? reserve = null)
    {
        var actor = principal.UserId;
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token, otherUserId: peer);
        await EnsureAllowedAsync(actor, peer, token);
        var sender = await CurrentInboxAsync(principal, inboxId, token);
        var inbox = await database.DirectMessageInboxes.AsNoTracking()
            .SingleOrDefaultAsync(row => row.UserId == peer && row.InboxId == peerInboxId, token);
        if (inbox is null || generation != inbox.Generation) throw Conflict();
        var now = _clock.GetUtcNow();
        var activeSessions = await database.AuthSessions.Where(session => session.UserId == peer &&
                                                                          session.DeviceId == inbox.DeviceId &&
                                                                          watchingSessions.Contains(session.Id) &&
                                                                          session.RevokedAt == null &&
                                                                          session.AccessExpiresAt > now)
            .Select(session => session.Id).ToArrayAsync(token);
        // Reserve under both profile locks, but never expose an uncommitted decision to a reconnecting client.
        // A terminal decline is authoritative even when the caller has gone offline. The caller's
        // current session and the exact invitation pair are still checked under the profile locks.
        var reserveEvenOffline = reserve is not null;
        var complete = activeSessions.Length > 0 || reserveEvenOffline
            ? reserve?.Invoke(sender, inbox, activeSessions)
            : null;
        var committed = false;
        try
        {
            if (reserve is not null && complete is null) activeSessions = [];
            await transaction.CommitAsync(token);
            committed = true;
            return (sender, inbox, activeSessions);
        }
        finally
        {
            complete?.Invoke(committed);
        }
    }

    /// <summary>Checks both authenticated endpoints without passing synchronization data to the database.</summary>
    public async Task<bool> CanSyncDevicesAsync(SessionPrincipal principal, Guid sourceInbox, Guid peerInbox,
        Guid peerSession, CancellationToken token)
    {
        if (sourceInbox == peerInbox || peerSession == principal.SessionId || principal.IsBot) return false;
        var now = _clock.GetUtcNow();
        var active =
            from session in database.AuthSessions.AsNoTracking()
            join device in database.UserDevices.AsNoTracking() on session.DeviceId equals device.Id
            join inbox in database.DirectMessageInboxes.AsNoTracking() on device.Id equals inbox.DeviceId
            where session.UserId == principal.UserId && device.UserId == principal.UserId &&
                  inbox.UserId == principal.UserId && device.RevokedAt == null && session.RevokedAt == null &&
                  session.AccessExpiresAt > now &&
                  (session.Id == principal.SessionId && inbox.InboxId == sourceInbox ||
                   session.Id == peerSession && inbox.InboxId == peerInbox)
            select session.Id;
        return await active.CountAsync(token) == 2;
    }

    public async Task<DirectMessageKeyBundleDto> ClaimPreKeyAsync(SessionPrincipal principal, Guid peer,
        ClaimDirectMessagePreKeyRequest request, CancellationToken token)
    {
        var actor = principal.UserId;
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token, otherUserId: peer);
        _ = await CurrentInboxAsync(principal, request.InboxId, token);
        if (actor != peer) await EnsureAllowedAsync(actor, peer, token);
        if (request.InboxId == request.RecipientInboxId) throw Forbidden();
        var inbox = await database.DirectMessageInboxes.AsNoTracking()
            .SingleOrDefaultAsync(row => row.UserId == peer && row.InboxId == request.RecipientInboxId, token);
        if (inbox is null || inbox.Generation != request.ExpectedGeneration) throw Conflict();
        var previous = await database.DirectMessagePreKeyClaims.AsNoTracking().SingleOrDefaultAsync(
            row => row.RequesterInboxId == request.InboxId && row.RequestId == request.RequestId, token);
        if (previous is not null)
        {
            if (previous.OwnerUserId != peer || previous.OwnerInboxId != inbox.InboxId || previous.Generation != inbox.Generation) throw Conflict();
            await transaction.CommitAsync(token);
            return new DirectMessageKeyBundleDto(new DirectMessagePublicIdentity(previous.Curve25519IdentityKey, previous.Ed25519IdentityKey),
                previous.Generation, new DirectMessagePreKey(previous.KeyId, previous.PublicKey, previous.Signature), previous.IsFallback);
        }

        await LockQueueAdmissionAsync(token);
        if (await database.DirectMessagePreKeyClaims.CountAsync(row => row.RequesterUserId == actor, token) >=
            MaximumClaimsPerProfile || await database.DirectMessagePreKeyClaims.CountAsync(token) >= MaximumClaims)
            throw QuotaExceeded();

        var prekey = await database.DirectMessageOneTimePreKeys.Where(row => row.InboxId == inbox.InboxId &&
                                                                             row.ClaimedByUserId == null)
            .OrderBy(row => row.PublishedAt).ThenBy(row => row.KeyId).FirstOrDefaultAsync(token);
        var key = prekey is null
            ? new DirectMessagePreKey(inbox.FallbackKeyId, inbox.FallbackPublicKey,
                inbox.FallbackSignature)
            : new DirectMessagePreKey(prekey.KeyId, prekey.PublicKey, prekey.Signature);
        prekey?.Claim(actor, request.RequestId);
        database.DirectMessagePreKeyClaims.Add(new DirectMessagePreKeyClaim(peer, actor, request.RequestId,
            inbox.Generation, key.KeyId, key.PublicKey, key.Signature, inbox.Curve25519IdentityKey,
            inbox.Ed25519IdentityKey, prekey is null, _clock.GetUtcNow(), inbox.InboxId, request.InboxId));
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return new DirectMessageKeyBundleDto(Identity(inbox), inbox.Generation, key, prekey is null);
    }

    public async Task<DirectMessageReceiptDto> SendAsync(SessionPrincipal principal, SendDirectMessageRequest request,
        CancellationToken token)
    {
        var actor = principal.UserId;
        var recipient = request.RecipientUserId;
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token, otherUserId: recipient);
        var senderInbox = await CurrentInboxAsync(principal, request.InboxId, token);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(_clock.GetUtcNow().ToUnixTimeMilliseconds());
        if (request.Copies is not { Count: > 0 and <= DirectMessageLimits.MaxCopies } ||
            request.Copies.DistinctBy(item => item.RecipientInboxId).Count() != request.Copies.Count)
            throw Invalid();
        var copies = request.Copies.ToDictionary(item => item.RecipientInboxId);
        var previous = await database.DirectMessageEnvelopes.AsNoTracking().Where(row =>
                row.SenderUserId == actor && row.EnvelopeId == request.EnvelopeId)
            .Select(row => new EnvelopeReceiptProjection(row.EnvelopeId, row.RecipientUserId, row.RecipientInboxId,
                row.ConversationUserId, row.RecipientGeneration, row.SenderInboxId, row.PayloadHash, row.SessionId,
                row.MessageType, row.ExpiresAt, row.DeliveredAt, row.RejectedAt, row.RemovedAt))
            .ToArrayAsync(token);
        if (previous.Length > 0)
        {
            if (previous.Length != copies.Count || previous.Any(row =>
                    row.ConversationUserId != recipient || row.SenderInboxId != senderInbox.InboxId ||
                    !copies.TryGetValue(row.RecipientInboxId, out var copy) ||
                    row.RecipientGeneration != copy.RecipientGeneration ||
                    row.PayloadHash != ComputePayloadHash(copy.Ciphertext) ||
                    row.SessionId != copy.SessionId || row.MessageType != copy.MessageType))
                throw Conflict();
            await transaction.CommitAsync(token);
            return AggregateReceipt(request.EnvelopeId, previous.Where(row => row.RecipientUserId == recipient)
                .Select(row => Receipt(row.EnvelopeId, row.ExpiresAt, row.DeliveredAt, row.RejectedAt, row.RemovedAt, now)));
        }

        await EnsureAllowedAsync(actor, recipient, token);
        // Both profiles are locked. Publish, block, revoke and this exact roster check serialize on these rows.
        var targets = await database.DirectMessageInboxes.Where(row =>
            (row.UserId == recipient || row.UserId == actor && row.InboxId != senderInbox.InboxId) &&
            database.UserDevices.Any(device => device.Id == row.DeviceId && device.UserId == row.UserId &&
                                                device.RevokedAt == null))
            .ToArrayAsync(token);
        if (targets.All(row => !(row.UserId == recipient)) || targets.Length != copies.Count ||
            targets.Any(row => !copies.TryGetValue(row.InboxId, out var copy) ||
                               copy.RecipientGeneration != row.Generation)) throw Conflict();

        // All copies use one activity decision. A later change of focus cannot move an already queued alert.
        var recipientModes = await database.NotificationDevices().Where(device => device.UserId == recipient)
            .ToDictionaryAsync(device => device.Id, device => device.NotificationMode, token);
        Guid? activeDevice = null;
        HashSet<Guid>? online = null;
        if (realtime is not null)
        {
            var enabled = recipientModes.Where(item => item.Value != Domain.Security.DeviceNotificationMode.Disabled)
                .Select(item => item.Key).ToArray();
            var eligible = await database.AuthSessions.AsNoTracking().Where(session =>
                    session.UserId == recipient && session.DeviceId != null && enabled.Contains(session.DeviceId.Value) &&
                    session.RevokedAt == null && session.AccessExpiresAt > now)
                .Select(session => new { session.Id, session.DeviceId }).ToArrayAsync(token);
            online = [.. eligible.Where(session => realtime.IsSessionConnected(session.Id))
                .Select(session => session.DeviceId!.Value)];
            activeDevice = realtime.ActiveNotificationDevice(recipient, eligible.Select(session => session.Id).ToHashSet(), now);
        }
        var hashes = copies.ToDictionary(item => item.Key, item => ComputePayloadHash(item.Value.Ciphertext));

        // The two locked profiles serialize all senders targeting these inboxes.
        var active = database.DirectMessageEnvelopes.Where(row => row.RemovedAt == null && row.ExpiresAt > now);
        var targetIds = copies.Keys.ToArray();
        var usage = await active.Where(row => targetIds.Contains(row.RecipientInboxId))
            .GroupBy(row => row.RecipientInboxId)
            .Select(group => new { InboxId = group.Key, Count = group.Count(), Characters = group.Sum(row => (long)row.PayloadCharacters) })
            .ToArrayAsync(token);
        if (usage.Any(row => row.Count >= MaximumPendingPerInbox ||
                row.Characters > MaximumPendingCharactersPerInbox - copies[row.InboxId].Ciphertext.Length))
            throw QuotaExceeded();

        // Keep admission serialized through commit, but resolve the roster and notification
        // state before acquiring the shared budget row.
        await LockQueueAdmissionAsync(token);
        var globalStats = await ReadQueueUsageAsync(active, token);
        if (globalStats.Count > DirectMessageQueueBudget.MaximumPendingEnvelopes - targets.Length ||
            globalStats.Characters > DirectMessageQueueBudget.MaximumPendingCharacters -
                request.Copies.Sum(item => (long)item.Ciphertext.Length)) throw QuotaExceeded();

        foreach (var target in targets)
        {
            var copy = copies[target.InboxId];
            database.DirectMessageEnvelopes.Add(new DirectMessageEnvelope(actor, target.UserId,
                senderInbox.InboxId, senderInbox.Generation, target.Generation, request.EnvelopeId, copy.SessionId,
                copy.MessageType, copy.Ciphertext, hashes[target.InboxId],
                senderInbox.Curve25519IdentityKey, senderInbox.Ed25519IdentityKey, copy.Ciphertext.Length,
                target.AllocateSequence(), now, now + Retention, target.InboxId, recipient,
                target.UserId == recipient && (online is null || online.Contains(target.DeviceId)) &&
                UserDevice.AllowsMessageAlert(recipientModes[target.DeviceId],
                    target.DeviceId, activeDevice)));
        }
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return new DirectMessageReceiptDto(request.EnvelopeId, DirectMessageDeliveryStatus.Queued, now + Retention);
    }

    public async Task<DirectMessagePageDto> ReadPendingAsync(SessionPrincipal principal, Guid inboxId, long after,
        int limit, CancellationToken token)
    {
        if (after < 0 || limit is < 1 or > DirectMessageLimits.MaxPageSize) throw Invalid();
        var actor = principal.UserId;

        // Empty polls need only a single read. Keep all failures and nonempty queues on the existing
        // locked path so revocation, inbox conflicts, and delivery retain their current serialization.
        if (!principal.IsBot && actor != Guid.Empty && principal.SessionId != Guid.Empty)
        {
            var probeTime = _clock.GetUtcNow();
            var eligible = EligiblePending(database, actor, inboxId, probeTime);
            var authorizedEmptyInbox =
                from session in database.AuthSessions.AsNoTracking()
                join user in HumanUsers(database) on session.UserId equals user.Id
                join candidate in database.DirectMessageInboxes.AsNoTracking() on session.UserId equals candidate.UserId
                where session.Id == principal.SessionId && session.UserId == actor && session.RevokedAt == null &&
                      session.AccessExpiresAt > probeTime &&
                      candidate.DeviceId == session.DeviceId && candidate.InboxId == inboxId && !eligible.Any(row =>
                          row.RecipientGeneration == candidate.Generation && row.Sequence > after)
                select session.Id;
            if (await authorizedEmptyInbox.AnyAsync(token)) return new DirectMessagePageDto([]);
        }

        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token);
        var inbox = await CurrentInboxAsync(principal, inboxId, token);
        var now = _clock.GetUtcNow();
        var rows = await EligiblePending(database, actor, inboxId, now).Where(row =>
                row.RecipientGeneration == inbox.Generation && row.Sequence > after)
            .OrderBy(row => row.Sequence).Take(limit)
            .Select(row => new DirectMessageEnvelopeDto(row.Sequence, row.SenderUserId, row.EnvelopeId,
                new DirectMessagePublicIdentity(row.SenderCurve25519IdentityKey, row.SenderEd25519IdentityKey),
                row.SenderGeneration, row.RecipientGeneration, row.SessionId, row.MessageType, row.Ciphertext!,
                row.ExpiresAt, row.SenderInboxId, row.ConversationUserId, row.NotificationTarget)).ToArrayAsync(token);
        await transaction.CommitAsync(token);
        return new DirectMessagePageDto(rows);
    }

    public async Task<(DirectMessageReceiptDto Receipt, bool NewlyDelivered)> AcknowledgeAsync(
        SessionPrincipal principal, Guid sender, Guid envelopeId, Guid inboxId, CancellationToken token)
    {
        var actor = principal.UserId;
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token, otherUserId: sender);
        var inbox = await CurrentInboxAsync(principal, inboxId, token);
        var envelope = await database.DirectMessageEnvelopes.SingleOrDefaultAsync(row =>
            row.RecipientUserId == actor && row.RecipientInboxId == inboxId &&
            row.SenderUserId == sender && row.EnvelopeId == envelopeId, token);
        if (envelope is null) throw Forbidden();
        var now = _clock.GetUtcNow();
        var newlyDelivered = false;
        switch (envelope.Resolve(now))
        {
            case DirectMessageEnvelopeStatus.Queued:
                await EnsureAllowedAsync(sender, envelope.ConversationUserId, token);
                if (envelope.RecipientGeneration != inbox.Generation) throw Conflict();
                // Both profiles are locked above. Acknowledge every copy, but wake the sender only
                // when the first recipient device establishes delivery for this envelope.
                newlyDelivered = actor != sender && !await database.DirectMessageEnvelopes.AnyAsync(row =>
                    row.SenderUserId == sender && row.EnvelopeId == envelopeId &&
                    row.RecipientUserId != sender && row.DeliveredAt != null, token);
                envelope.Acknowledge(now);
                break;
            case DirectMessageEnvelopeStatus.Expired:
                envelope.Expire(now);
                break;
            case DirectMessageEnvelopeStatus.Delivered or DirectMessageEnvelopeStatus.Rejected:
                break;
        }
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return (Receipt(envelope, now), newlyDelivered);
    }

    public async Task<DirectMessageReceiptDto> ReceiptAsync(SessionPrincipal principal, Guid envelopeId, Guid inboxId,
        CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token);
        _ = await CurrentInboxAsync(principal, inboxId, token);
        var receipts = await database.DirectMessageEnvelopes.AsNoTracking().Where(row =>
                row.SenderUserId == principal.UserId && row.EnvelopeId == envelopeId &&
                row.RecipientUserId != row.SenderUserId)
            .Select(row => new { row.ExpiresAt, row.DeliveredAt, row.RejectedAt, row.RemovedAt })
            .ToArrayAsync(token);
        await transaction.CommitAsync(token);
        var now = _clock.GetUtcNow();
        return AggregateReceipt(envelopeId, receipts.Select(row =>
            Receipt(envelopeId, row.ExpiresAt, row.DeliveredAt, row.RejectedAt, row.RemovedAt, now)));
    }

    private static DirectMessageReceiptDto AggregateReceipt(Guid id, IEnumerable<DirectMessageReceiptDto> receipts)
    {
        // Copies to other devices of the author never establish delivery to the conversation partner.
        return receipts.OrderBy(row => row.Status switch
        {
            DirectMessageDeliveryStatus.Delivered => 0,
            DirectMessageDeliveryStatus.Queued => 1,
            DirectMessageDeliveryStatus.Expired => 2,
            _ => 3
        }).FirstOrDefault() ?? new DirectMessageReceiptDto(id, DirectMessageDeliveryStatus.Unknown, null);
    }

    public async Task SetBlockAsync(SessionPrincipal principal, Guid peer, Guid inboxId, bool blocked,
        CancellationToken token)
    {
        var actor = principal.UserId;
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        await SessionMutationAccess.RequireAsync(database, principal, _clock, token, otherUserId: peer);
        _ = await CurrentInboxAsync(principal, inboxId, token);
        if (actor == peer || !await IsHumanAsync(peer, token)) throw Forbidden();
        var existing = await database.DirectMessageBlocks.SingleOrDefaultAsync(
            row => row.OwnerUserId == actor && row.BlockedUserId == peer, token);
        var now = _clock.GetUtcNow();
        switch (blocked, existing)
        {
            case (true, null):
                database.DirectMessageBlocks.Add(new DirectMessageBlock(actor, peer, now));
                break;
            case (false, not null):
                database.DirectMessageBlocks.Remove(existing);
                break;
        }
        if (blocked)
        {
            await RejectConversationAsync(actor, peer, now, token);
        }

        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    private async Task RejectConversationAsync(Guid actor, Guid peer, DateTimeOffset now, CancellationToken token)
    {
        bool Matches(DirectMessageEnvelope row) => row.Ciphertext != null &&
            (row.ConversationUserId == actor && row.SenderUserId == peer ||
             row.ConversationUserId == peer && row.SenderUserId == actor);

        // Bulk updates bypass EF's change tracker. Apply the domain operation to any
        // already tracked copies first so their in-memory state remains consistent.
        var tracked = database.ChangeTracker.Entries<DirectMessageEnvelope>()
            .Where(entry => entry.State != EntityState.Deleted && Matches(entry.Entity))
            .Select(entry => entry.Entity).ToArray();
        foreach (var envelope in tracked) envelope.Reject(now);
        if (tracked.Length > 0) await database.SaveChangesAsync(token);

        var queued = database.DirectMessageEnvelopes.Where(row => row.Ciphertext != null &&
            (row.ConversationUserId == actor && row.SenderUserId == peer ||
             row.ConversationUserId == peer && row.SenderUserId == actor));

        // Reject delegates expired envelopes to Expire, which preserves receipts
        // already marked delivered or rejected.
        await queued.Where(row => row.ExpiresAt <= now && row.DeliveredAt == null && row.RejectedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Ciphertext, (string?)null)
                .SetProperty(row => row.NotificationTarget, (bool?)null)
                .SetProperty(row => row.RemovedAt, row => row.RemovedAt ?? now), token);
        await queued.Where(row => row.ExpiresAt > now)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Ciphertext, (string?)null)
                .SetProperty(row => row.NotificationTarget, (bool?)null)
                .SetProperty(row => row.RemovedAt, row => row.RemovedAt ?? row.RejectedAt ?? now)
                .SetProperty(row => row.RejectedAt, row => row.RejectedAt ?? now), token);
    }

    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, int limit, CancellationToken token)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, token);
        await using var transaction = await BeginTransactionAsync(token);
        var expired = await database.DirectMessageEnvelopes.Where(row => row.Ciphertext != null &&
                                                                         row.ExpiresAt <= now &&
                                                                         row.DeliveredAt == null &&
                                                                         row.RejectedAt == null)
            .OrderBy(row => row.ExpiresAt).Take(limit).ToArrayAsync(token);
        foreach (var envelope in expired) envelope.Expire(now);
        var receiptCutoff = now - Retention;
        var old = await database.DirectMessageEnvelopes.Where(row => row.RemovedAt != null &&
                                                                     row.ExpiresAt <= receiptCutoff)
            .OrderBy(row => row.ExpiresAt).Take(limit).ToArrayAsync(token);
        database.DirectMessageEnvelopes.RemoveRange(old);
        var claims = await database.DirectMessagePreKeyClaims.Where(row => row.CreatedAt <= receiptCutoff)
            .OrderBy(row => row.CreatedAt).Take(limit).ToArrayAsync(token);
        database.DirectMessagePreKeyClaims.RemoveRange(claims);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return expired.Length + old.Length + claims.Length;
    }

    private async Task AddPrekeysAsync(Guid user, Guid inboxId, IReadOnlyList<DirectMessagePreKey> keys, DateTimeOffset now,
        CancellationToken token)
    {
        if (keys.Count == 0) return;
        var ids = keys.Select(key => key.KeyId).ToArray();
        var existing = await database.DirectMessageOneTimePreKeys.AsNoTracking()
            .Where(row => row.InboxId == inboxId && ids.Contains(row.KeyId)).ToDictionaryAsync(row => row.KeyId, token);
        var count = await database.DirectMessageOneTimePreKeys.CountAsync(row => row.InboxId == inboxId &&
            row.ClaimedByUserId == null, token);
        var remaining = Math.Min(MaximumPublishedPrekeys - count, MaximumRememberedPrekeys -
                                                                  await database.DirectMessageOneTimePreKeys.CountAsync(
                                                                      row => row.InboxId == inboxId, token));
        foreach (var key in keys)
        {
            if (existing.TryGetValue(key.KeyId, out var previous))
            {
                if (previous.PublicKey != key.PublicKey || previous.Signature != key.Signature) throw Conflict();
                continue;
            }

            if (remaining-- > 0)
                database.DirectMessageOneTimePreKeys.Add(new DirectMessageOneTimePreKey(user, key.KeyId, key.PublicKey,
                    key.Signature, now, inboxId));
        }
    }

    private Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken token) =>
        database.Database.IsSqlite()
            ? database.Database.BeginTransactionAsync(token)
            : database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);

    private async Task LockQueueAdmissionAsync(CancellationToken token)
    {
        var locked = await database.DirectMessageQueueBudgets
            .Where(row => row.Id == DirectMessageQueueBudget.SingletonId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Version, row => row.Version + 1), token);
        if (locked != 1) throw new InvalidOperationException("The direct-message queue budget row is missing.");
    }

    private async Task<DirectMessageInbox> CurrentInboxAsync(SessionPrincipal principal, Guid inboxId,
        CancellationToken token)
    {
        if (!await IsHumanAsync(principal.UserId, token)) throw Forbidden();
        var inbox = await database.DirectMessageInboxes.AsNoTracking()
            .SingleOrDefaultAsync(row => row.UserId == principal.UserId && row.InboxId == inboxId &&
                database.AuthSessions.Any(session => session.Id == principal.SessionId &&
                    session.UserId == row.UserId && session.DeviceId == row.DeviceId), token);
        return inbox ?? throw Conflict();
    }

    private async Task EnsureAllowedAsync(Guid actor, Guid peer, CancellationToken token)
    {
        if (!await CanExchangeDirectMessagesAsync(actor, peer, token)) throw Forbidden();
    }

    private Task<bool> IsHumanAsync(Guid id, CancellationToken token) =>
        HumanUsers(database).AnyAsync(user => user.Id == id, token);

    private static IQueryable<User> HumanUsers(RokatDbContext database) =>
        database.Users.AsNoTracking().Where(user => user.BotInstallationId == null &&
                                                    database.ProfileCredentials.Any(credential =>
                                                        credential.UserId == user.Id));

    private static IQueryable<DirectMessageEnvelope> EligiblePending(RokatDbContext database, Guid recipient, Guid inboxId,
        DateTimeOffset now) => database.DirectMessageEnvelopes.AsNoTracking().Where(row =>
        row.RecipientUserId == recipient && row.RecipientInboxId == inboxId && row.Ciphertext != null && row.RemovedAt == null &&
        row.ExpiresAt > now &&
        !database.DirectMessageBlocks.Any(block =>
            block.OwnerUserId == row.ConversationUserId && block.BlockedUserId == row.SenderUserId) &&
        !database.DirectMessageBlocks.Any(block =>
            block.OwnerUserId == row.SenderUserId && block.BlockedUserId == row.ConversationUserId));

    private static DirectMessagePublicIdentity Identity(DirectMessageInbox inbox) =>
        new(inbox.Curve25519IdentityKey, inbox.Ed25519IdentityKey);

    private static bool HasSameBundle(DirectMessageInbox inbox, PublishDirectMessageKeysRequest request) =>
        Identity(inbox) == request.Identity && inbox.FallbackKeyId == request.FallbackKey.KeyId &&
        inbox.FallbackPublicKey == request.FallbackKey.PublicKey &&
        inbox.FallbackSignature == request.FallbackKey.Signature;

    private static string ComputePayloadHash(string ciphertext)
    {
        var byteCount = Encoding.UTF8.GetByteCount(ciphertext);
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(ciphertext.AsSpan(), rented.AsSpan(0, byteCount));
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(rented.AsSpan(0, written), digest);
            return Convert.ToHexString(digest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private static DirectMessageReceiptDto Receipt(DirectMessageEnvelope envelope, DateTimeOffset now) =>
        Receipt(envelope.EnvelopeId, envelope.ExpiresAt, envelope.Resolve(now));

    private static DirectMessageReceiptDto Receipt(Guid envelopeId, DateTimeOffset expiresAt,
        DateTimeOffset? deliveredAt, DateTimeOffset? rejectedAt, DateTimeOffset? removedAt, DateTimeOffset now) =>
        Receipt(envelopeId, expiresAt,
            DirectMessageEnvelope.Resolve(expiresAt, deliveredAt, rejectedAt, removedAt, now));

    private static DirectMessageReceiptDto Receipt(Guid envelopeId, DateTimeOffset expiresAt,
        DirectMessageEnvelopeStatus state) => new(envelopeId, state switch
        {
            DirectMessageEnvelopeStatus.Queued => DirectMessageDeliveryStatus.Queued,
            DirectMessageEnvelopeStatus.Delivered => DirectMessageDeliveryStatus.Delivered,
            DirectMessageEnvelopeStatus.Expired => DirectMessageDeliveryStatus.Expired,
            DirectMessageEnvelopeStatus.Rejected => DirectMessageDeliveryStatus.Rejected,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        }, expiresAt);

    private static async Task<QueueUsage> ReadQueueUsageAsync(IQueryable<DirectMessageEnvelope> active,
        CancellationToken token) => await active.GroupBy(_ => 1)
        .Select(group => new QueueUsage(group.LongCount(), group.Sum(row => (long)row.PayloadCharacters)))
        .SingleOrDefaultAsync(token) ?? QueueUsage.Empty;

    private sealed record QueueUsage(long Count, long Characters)
    {
        public static QueueUsage Empty { get; } = new(0, 0);
    }

    private sealed record EnvelopeReceiptProjection(
        Guid EnvelopeId,
        Guid RecipientUserId,
        Guid RecipientInboxId,
        Guid ConversationUserId,
        long RecipientGeneration,
        Guid SenderInboxId,
        string PayloadHash,
        string SessionId,
        int MessageType,
        DateTimeOffset ExpiresAt,
        DateTimeOffset? DeliveredAt,
        DateTimeOffset? RejectedAt,
        DateTimeOffset? RemovedAt);

    private static TextChannelException Invalid() =>
        new(ApiErrorCodes.MessageInvalid, "The direct-message request is invalid.");

    private static TextChannelException Forbidden() =>
        new(ApiErrorCodes.Forbidden, "The direct-message operation is not allowed.");

    private static TextChannelException Conflict() =>
        new(ApiErrorCodes.Conflict, "The direct-message state has changed.");

    private static TextChannelException QuotaExceeded() =>
        new(ApiErrorCodes.RateLimited, "The direct-message queue is full.");
}
