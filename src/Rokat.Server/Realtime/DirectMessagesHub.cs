using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.DirectMessages;
using Rokat.Server.Security;

namespace Rokat.Server.Realtime;

/// <summary>Authenticates private-message inbox subscriptions and relays transient encrypted P2P signaling.</summary>
public sealed class DirectMessagesHub(
    SessionService sessions,
    DirectMessageStore directMessages,
    DirectMessageWatcherRegistry watchers,
    ApiProtection protection,
    RealtimeConnectionRegistry realtimeConnections,
    DirectInvitationRegistry invitations,
    DeviceSyncWindows syncWindows,
    ILogger<DirectMessagesHub>? logger = null) : Hub
{
    public const string DirectMessagesChangedEvent = "DirectMessagesChanged";
    public const string DirectMessageSignalEvent = "DirectMessageSignal";
    private const string InvitationChangedEvent = "DirectInvitationChanged";

    private static readonly object AuthorizationKey = new();
    private static readonly object ConnectionLeasesKey = new();
    private readonly ILogger<DirectMessagesHub> _logger = logger ?? NullLogger<DirectMessagesHub>.Instance;

    public override async Task OnConnectedAsync()
    {
        var httpContext = Context.GetHttpContext();
        var clientKey = httpContext is null ? "unknown" : ApiProtection.ClientKey(httpContext);
        if (!protection.TryConsume("hub.handshake", clientKey, 240, 60)) throw RateLimited();
        var accessToken = httpContext is null ? null : AccessCredentials.BearerToken(httpContext.Request);
        if (string.IsNullOrWhiteSpace(accessToken)) throw SessionExpired();
        var leases = new ConnectionLeases();
        try
        {
            var principal = await HubSessionAuthentication.AuthenticateAsync(Context, sessions, protection, accessToken);
            if (principal.IsBot) throw Forbidden();
            leases.Add(protection.TryEnter("hub.connections", "all", 4096, 4096));
            leases.Add(protection.TryEnter("hub.profile-connections", principal.UserId.ToString("D"), 16, 4096));
            leases.Add(protection.TryEnter("hub.session-connections", principal.SessionId.ToString("D"), 8, 4096));
            if (!leases.IsComplete) throw RateLimited();
            realtimeConnections.Register(Context.ConnectionId, principal.UserId, principal.SessionId, Context.Abort);
            // A revocation that committed before registration must still reject the handshake.
            var current = await HubSessionAuthentication.AuthenticateAsync(Context, sessions, protection, accessToken);
            if (current.UserId != principal.UserId || current.SessionId != principal.SessionId || current.IsBot)
                throw Forbidden();
            Context.ConnectionAborted.ThrowIfCancellationRequested();
            Context.Items[ConnectionLeasesKey] = leases;
            Context.Items[AuthorizationKey] = new ConnectionAuthorization(current, accessToken);
            await base.OnConnectedAsync();
        }
        catch (Exception exception)
        {
            SafeHubHandshakeLogging.Write(_logger, Context, nameof(DirectMessagesHub), exception);
            realtimeConnections.Remove(Context.ConnectionId);
            leases.Dispose();
            throw;
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        syncWindows.Disconnect(Context.ConnectionId);
        watchers.Remove(Context.ConnectionId);
        realtimeConnections.Remove(Context.ConnectionId);
        Context.Items.Remove(AuthorizationKey);
        if (Context.Items.Remove(ConnectionLeasesKey, out var connectionLeases))
            (connectionLeases as IDisposable)?.Dispose();
        await base.OnDisconnectedAsync(exception);
    }

    public async Task<DirectMessageInboxDto> WatchDirectMessages(WatchDirectMessagesRequest request)
    {
        var principal = await AuthenticateAsync();
        if (!protection.TryConsume("direct-message.watch", principal.UserId.ToString("D"), 16, 16 / 60d))
            throw RateLimited();
        if (request is null || request.InboxId == Guid.Empty) throw Invalid();
        var inbox = await directMessages.WatchAsync(principal, request.InboxId,
            (current, expiry) => watchers.PrepareRegistration(Context.ConnectionId, principal.UserId, current.DeviceId, current.InboxId,
                current.Generation, principal.SessionId, expiry, Context.ConnectionAborted),
            Context.ConnectionAborted);
        return new DirectMessageInboxDto(inbox.InboxId, inbox.Generation);
    }

    public async Task<bool> RelayDirectMessageSignal(RelayDirectMessageSignalRequest request)
    {
        var principal = await AuthenticateAsync();
        if (!protection.TryConsume("direct-message.signal", principal.UserId.ToString("D"), 120, 2))
            throw RateLimited();
        if (request is null || request.InboxId == Guid.Empty || request.RecipientUserId == Guid.Empty ||
            request.TransferId == Guid.Empty || request.InvitationId == Guid.Empty ||
            request.RecipientInboxId == Guid.Empty || !Enum.IsDefined(request.Action) || request.RecipientGeneration < 1 ||
            string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId.Length != 43 ||
            request.MessageType is < 0 or > 1 || string.IsNullOrWhiteSpace(request.Ciphertext) ||
            request.Ciphertext.Length > DirectMessageLimits.MaxSignalCharacters ||
            !DirectMessageBase64.IsCanonical(request.SessionId, 32) ||
            !DirectMessageBase64.IsCanonical(request.Ciphertext))
            throw Invalid();
        DirectInvitationRegistry.InvitationUpdate? update = null;
        var (sender, recipient, activeSessions) = await directMessages.AuthorizePeerSignalAsync(principal,
            request.InboxId, request.RecipientUserId, request.RecipientInboxId, request.RecipientGeneration,
            watchers.Sessions(request.RecipientUserId, request.RecipientGeneration), Context.ConnectionAborted,
            (source, target, active) =>
                watchers.Matches(Context.ConnectionId, principal.UserId, source.InboxId, source.Generation) &&
                (request.Action is DirectSignalAction.Decline or DirectSignalAction.End ||
                 watchers.Connections(target.UserId, target.InboxId, target.Generation, active).Count != 0)
                    ? invitations.Prepare(principal.UserId, principal.DeviceName, request, out update)
                    : null);
        if (update is not null)
            await NotifyDecisionAsync(Clients.Clients(watchers.Connections(update.Participants)), update.Notice,
                CancellationToken.None);
        if (!watchers.Matches(Context.ConnectionId, principal.UserId, sender.InboxId, sender.Generation)) return false;
        var recipientConnections = watchers.Connections(request.RecipientUserId, recipient.InboxId,
            request.RecipientGeneration, activeSessions);
        if (recipientConnections.Count == 0) return false;
        var notice = new DirectMessageSignalNotice(principal.UserId,
            new DirectMessagePublicIdentity(sender.Curve25519IdentityKey, sender.Ed25519IdentityKey),
            sender.Generation, request.RecipientGeneration, request.TransferId, request.SessionId,
            request.MessageType, request.Ciphertext, sender.InboxId, request.InvitationId, request.Action);
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);
        relay.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await Clients.Clients(recipientConnections).SendAsync(DirectMessageSignalEvent, notice, relay.Token);
            return true;
        }
        catch (OperationCanceledException) when (!Context.ConnectionAborted.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static async Task NotifyDecisionAsync(IClientProxy recipients, DirectInvitationNotice notice,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await recipients.SendAsync(InvitationChangedEvent, notice, deadline.Token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
                                          exception is OperationCanceledException or IOException)
        {
            // A lagging watch must not block the winner. Clients also reconcile the authoritative state.
        }
    }

    public async Task<bool> RenewDirectMessagePeerLease(DirectMessagePeerLeaseRequest request)
    {
        var principal = await AuthenticateAsync();
        if (!protection.TryConsume("direct-message.peer-lease", principal.UserId.ToString("D"), 120, 2))
            throw RateLimited();
        if (request is null || request.InboxId == Guid.Empty || request.PeerUserId == Guid.Empty ||
            request.PeerInboxId == Guid.Empty || request.InvitationId == Guid.Empty ||
            request.PeerGeneration < 1) throw Invalid();
        var (sender, peer, activeSessions) = await directMessages.AuthorizePeerSignalAsync(principal, request.InboxId,
            request.PeerUserId, request.PeerInboxId, request.PeerGeneration, watchers.Sessions(request.PeerUserId, request.PeerGeneration),
            Context.ConnectionAborted);
        return watchers.Matches(Context.ConnectionId, principal.UserId, sender.InboxId, sender.Generation) &&
               watchers.Connections(request.PeerUserId, peer.InboxId, peer.Generation, activeSessions).Count > 0 &&
               invitations.Renew(principal.UserId, request);
    }

    public async Task<DirectInvitationNotice> ReadDirectInvitation(DirectInvitationRequest request)
    {
        var principal = await AuthenticateAsync();
        if (request is null || request.InvitationId == Guid.Empty || request.InboxId == Guid.Empty) throw Invalid();
        if (!protection.TryConsume("direct-message.invitation", principal.UserId.ToString("D"), 120, 4))
            throw RateLimited();
        return !watchers.Owns(Context.ConnectionId, principal.UserId, principal.SessionId, request.InboxId)
            ? throw Forbidden()
            : invitations.Read(principal.UserId, request);
    }

    public async Task<bool> RelayDeviceSync(DeviceSyncFrame frame)
    {
        if (frame is not { Payload.Length: > 0 and <= DeviceSyncLimits.MaxPayloadCharacters } ||
            frame.Sequence < 0 || !Enum.IsDefined(frame.Kind)) throw Invalid();
        var principal = await AuthenticateAsync();
        if (!protection.TryConsume("device-sync.frame", principal.SessionId.ToString("N"), 128, 64))
            throw RateLimited();
        if (!watchers.Owns(Context.ConnectionId, principal.UserId, principal.SessionId, frame.InboxId))
            throw Forbidden();
        var bound = frame.Kind == DeviceSyncKind.Request ? null : syncWindows.BoundTarget(Context.ConnectionId, frame);
        if (frame.Kind != DeviceSyncKind.Request && bound is null) return false;
        if (watchers.FindDevice(principal.UserId, frame.RecipientInboxId, bound) is not { } target ||
            !await directMessages.CanSyncDevicesAsync(principal, frame.InboxId, frame.RecipientInboxId, target.Session,
                Context.ConnectionAborted)) return false;
        if (!syncWindows.TryForward(Context.ConnectionId, target.Connection, frame)) return false;
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);
        relay.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            // A receiver that stopped reading must not stall this socket's call or file lease renewals.
            await Clients.Client(target.Connection).SendAsync("DeviceSync", frame, relay.Token);
            return true;
        }
        catch (OperationCanceledException) when (!Context.ConnectionAborted.IsCancellationRequested)
        {
            syncWindows.Cancel(Context.ConnectionId, frame.TransferId);
            return false;
        }
        catch
        {
            syncWindows.Cancel(Context.ConnectionId, frame.TransferId);
            throw;
        }
    }

    private async Task<SessionPrincipal> AuthenticateAsync()
    {
        var current = Context.Items.TryGetValue(AuthorizationKey, out var value) &&
                      value is ConnectionAuthorization authorization
            ? authorization
            : throw SessionExpired();
        var principal = await HubSessionAuthentication.AuthenticateAsync(Context, sessions, protection,
            current.AccessToken);
        if (principal.UserId != current.UserId || principal.SessionId != current.SessionId || principal.IsBot)
            throw Forbidden();
        return principal;
    }

    private static HubException Invalid() =>
        new($"{ApiErrorCodes.MessageInvalid}: The direct-message request is invalid.");

    private static HubException Forbidden() =>
        new($"{ApiErrorCodes.Forbidden}: The direct-message operation is not allowed.");

    private static HubException SessionExpired() =>
        new($"{ApiErrorCodes.SessionExpired}: The connection is not authenticated.");

    private static HubException RateLimited() =>
        new($"{ApiErrorCodes.RateLimited}: Too many requests.");

    /// <summary>Retains the connection identity and transport credential without exposing the token in diagnostics.</summary>
    private sealed class ConnectionAuthorization(SessionPrincipal principal, string accessToken)
    {
        public Guid UserId { get; } = principal.UserId;
        public Guid SessionId { get; } = principal.SessionId;
        public string AccessToken { get; } = accessToken;
    }

    /// <summary>Holds bounded global, profile and session connection slots until the hub disconnects.</summary>
    private sealed class ConnectionLeases : IDisposable
    {
        private readonly List<IDisposable?> _leases = [];
        public bool IsComplete => _leases.All(lease => lease is not null);

        public void Add(IDisposable? lease) => _leases.Add(lease);

        public void Dispose()
        {
            foreach (var lease in _leases) lease?.Dispose();
            _leases.Clear();
        }
    }
}
