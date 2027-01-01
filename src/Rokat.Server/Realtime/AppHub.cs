using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;
using Rokat.Server.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Realtime;

/// <summary>Application messages and events. Audio/video continue to use SFU.</summary>
public sealed class AppHub(
    TextChannelService textChannels,
    TextReactionService textReactions,
    SessionService sessions,
    ChannelAuthorizationService authorization,
    ChannelSubscriptionRegistry subscriptions,
    RealtimeAudienceService audience,
    GameActivityRegistry gameActivities,
    ProfilePresencePublisher profilePublisher,
    IAfkStore afk,
    ProfileActivityRegistry profileActivity,
    RokatDbContext database,
    ApiProtection protection,
    RealtimeConnectionRegistry realtimeConnections,
    TimeProvider? timeProvider = null,
    Bots.BotEphemeralTypingState? botTyping = null,
    ILogger<AppHub>? logger = null,
    DirectMessageStore? directMessages = null,
    IMediaSessionStore? mediaSessions = null) : Hub<IAppClient>
{
    private static readonly object AuthorizationKey = new();
    private static readonly object ConnectionLeasesKey = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ILogger<AppHub> _logger = logger ?? NullLogger<AppHub>.Instance;

    /// <summary>Delivers a personal message or current voice invitation to connected eligible recipients.</summary>
    public async Task SendQuickNotification(QuickNotificationRequest request)
    {
        var principal = await AuthenticateAsync();
        if (!protection.TryConsume("hub.quick-notification", principal.UserId.ToString("D"), 8, 0.5))
            throw RateLimited();

        var message = request?.Message?.Trim();
        var hasMessage = !string.IsNullOrEmpty(message);
        var requestedChannel = request?.VoiceChannelId ?? Guid.Empty;
        var hasVoiceChannel = requestedChannel != Guid.Empty;
        if (request is null || request.RecipientUserId == Guid.Empty || request.RecipientUserId == principal.UserId ||
            hasMessage == hasVoiceChannel || request.VoiceChannelId == Guid.Empty ||
            request.Message is { Length: > QuickNotificationLimits.MaximumMessageLength } ||
            request.Message is not null && !hasMessage)
            throw InvalidQuickNotification();

        var cancellationToken = Context.ConnectionAborted;
        Guid? voiceChannelId = null;
        string? voiceChannelName = null;
        if (hasVoiceChannel)
        {
            if (mediaSessions is null) throw ForbiddenQuickNotification();
            var channel = await textChannels.GetChannelAsync(principal.UserId, requestedChannel, cancellationToken);
            if (channel is not { Type: TextChannelKind.Voice, ArchivedAt: null, IsAfk: false } ||
                await mediaSessions.GetCurrentChannelAsync(principal, cancellationToken) != requestedChannel)
                throw ForbiddenQuickNotification();

            voiceChannelId = requestedChannel;
            voiceChannelName = channel.Name;
        }

        if (directMessages is null || !await directMessages.CanExchangeDirectMessagesAsync(principal.UserId,
                request.RecipientUserId, cancellationToken)) return;

        var recipient = await database.Users.AsNoTracking()
            .Where(user => user.Id == request.RecipientUserId)
            .Select(user => new { user.PresencePreference })
            .SingleOrDefaultAsync(cancellationToken);
        if (recipient is null || recipient.PresencePreference == PresencePreference.DoNotDisturb) return;

        if (hasVoiceChannel)
        {
            var recipientPermissions = await authorization.GetEffectiveAsync(request.RecipientUserId,
                requestedChannel, cancellationToken);
            if (!recipientPermissions.Has(Permission.ViewChannel | Permission.Connect)) return;

            var now = _clock.GetUtcNow();
            if (await database.MemberTimeouts.AsNoTracking().AnyAsync(timeout =>
                    timeout.UserId == request.RecipientUserId && timeout.ExpiresAt > now, cancellationToken)) return;
            var joinRestricted = await database.MediaRestrictions.AsNoTracking().AnyAsync(restriction =>
                restriction.UserId == request.RecipientUserId && restriction.ChannelId == requestedChannel &&
                restriction.DenyJoin && restriction.RevokedAt == null &&
                (restriction.ExpiresAt == null || restriction.ExpiresAt > now), cancellationToken);
            if (joinRestricted) return;
        }

        var registered = subscriptions.GetRegisteredConnections(request.RecipientUserId);
        if (registered.Length == 0) return;

        var candidates = registered.Select(connection => new RealtimeAudienceSession(connection.SessionId,
            connection.UserId)).Distinct().ToArray();
        var admission = await audience.CheckAsync(candidates, [], cancellationToken);
        var eligibleConnections = registered
            .Where(connection => admission.UsableSessions.Contains(new RealtimeAudienceSession(connection.SessionId,
                connection.UserId)))
            .Select(connection => connection.ConnectionId)
            .ToArray();
        if (eligibleConnections.Length == 0) return;

        var senderName = await database.Users.AsNoTracking()
            .Where(user => user.Id == principal.UserId)
            .Select(user => user.DisplayName)
            .SingleAsync(cancellationToken);
        await ((Hub)this).Clients.Clients(eligibleConnections).SendAsync(nameof(QuickNotificationReceived),
            new QuickNotificationReceived(principal.UserId, senderName, voiceChannelId, voiceChannelName, message),
            cancellationToken);
    }

    public override async Task OnConnectedAsync()
    {
        var httpContext = Context.GetHttpContext();
        var clientKey = httpContext is null ? "unknown" : ApiProtection.ClientKey(httpContext);
        if (!protection.TryConsume("hub.handshake", clientKey, 240, 60))
            throw RateLimited();
        using var handshake = protection.TryEnter("hub.handshake-work", clientKey, 32, 128);
        if (handshake is null) throw RateLimited();
        var globalLease = protection.TryEnter("hub.connections", "all", 4096, 4096);
        if (globalLease is null) throw RateLimited();
        var leases = new ConnectionLeases(globalLease);
        var accessToken = httpContext is null ? null : AccessCredentials.BearerToken(httpContext.Request);
        try
        {
            var principal = await AuthenticateTokenAsync(accessToken);
            leases.User = protection.TryEnter("hub.profile-connections", principal.UserId.ToString("D"), 16, 4096);
            if (leases.User is null) throw RateLimited();
            leases.Session = protection.TryEnter("hub.session-connections", principal.SessionId.ToString("D"), 8, 4096);
            if (leases.Session is null) throw RateLimited();
            realtimeConnections.Register(Context.ConnectionId, principal.UserId, principal.SessionId, Context.Abort, principal.DeviceId);
            Context.ConnectionAborted.ThrowIfCancellationRequested();
            // Register the transport before the final durable check. A concurrent revocation either
            // sees this connection and aborts it, or has already persisted and this check rejects it.
            var currentPrincipal = await AuthenticateTokenAsync(accessToken);
            if (currentPrincipal.UserId != principal.UserId || currentPrincipal.SessionId != principal.SessionId)
                throw new HubException($"{ApiErrorCodes.Forbidden}: The connection identity cannot be changed.");
            Context.ConnectionAborted.ThrowIfCancellationRequested();
            principal = currentPrincipal;
            Context.Items[ConnectionLeasesKey] = leases;
            Context.Items[AuthorizationKey] = new ConnectionAuthorization(principal, accessToken!);
            // Register before reading visibility so a concurrent metadata publication can add newly granted scopes.
            // Seen scopes are a candidate index only; every delivery still checks durable admission and permissions.
            foreach (var channel in await textChannels.GetChannelsAsync(principal.UserId, Context.ConnectionAborted))
                subscriptions.RecordSeen(Context.ConnectionId, channel.Id);
            await ((Hub)this).Clients.Caller.SendAsync(nameof(IAppClient.AfkSettingsChanged),
                await afk.ReadSettingsAsync(Context.ConnectionAborted), Context.ConnectionAborted);
            await base.OnConnectedAsync();
        }
        catch (Exception exception)
        {
            SafeHubHandshakeLogging.Write(_logger, Context, nameof(AppHub), exception);
            Context.Items.Remove(AuthorizationKey);
            realtimeConnections.Remove(Context.ConnectionId);
            Context.Items.Remove(ConnectionLeasesKey);
            leases.Dispose();
            throw;
        }
    }

    /// <summary>Accepts the client's threshold decision; missing reports never initiate an AFK move.</summary>
    public async Task<AfkStateResponse> ReportActivity(ReportActivityRequest request)
    {
        // Input age is measured from receipt. Queueing behind AFK work must not move the apparent
        // input into the future and make this device look newer than a later report from another one.
        var receivedAt = _clock.GetUtcNow();
        if (request is null || request.InteractionAgeMilliseconds < 0)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: An activity report is required.");
        EnsurePresenceRequestRate();
        var principal = await AuthenticateAsync();
        try
        {
            var result = await afk.ReportAsync(principal, request, Context.ConnectionAborted);
            if (request.SettingsVersion != result.Settings.Version) return result;

            if (profileActivity.UpdateActivity(principal.UserId, principal.SessionId, request.IsActive))
                database.NotifyProfileActivityChanged(principal.UserId);

            if (principal.DeviceId is not { } deviceId) return result;

            var now = _clock.GetUtcNow();
            var timeout = TimeSpan.FromMinutes(result.Settings.TimeoutMinutes);
            var age = TimeSpan.FromMilliseconds(request.InteractionAgeMilliseconds ?? int.MaxValue);
            DateTimeOffset? input = request.IsActive && age < timeout ? receivedAt - age : null;
            var until = receivedAt + PresenceConstants.OnlineTimeToLive;
            if (input is { } interaction && interaction + timeout < until) until = interaction + timeout;
            if (realtimeConnections.ReportInteraction(Context.ConnectionId, principal, input, until) && input is { } seen)
            {
                await database.UserDevices.Where(device => device.Id == deviceId &&
                        device.UserId == principal.UserId && device.RevokedAt == null &&
                        (device.LastSeenAt == null || device.LastSeenAt < seen))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(device => device.LastSeenAt, seen),
                        Context.ConnectionAborted);
            }
            await realtimeConnections.NotifyDeviceRoutingAsync(principal.UserId, database, now);

            return result;
        }
        catch (ArgumentException exception)
        {
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: {exception.Message}");
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.Remove(ConnectionLeasesKey, out var lease) && lease is IDisposable connectionLeases)
            connectionLeases.Dispose();
        Context.Items.Remove(AuthorizationKey, out var previousAuthorization);
        realtimeConnections.Remove(Context.ConnectionId);
        gameActivities.RemoveConnection(Context.ConnectionId);
        if (previousAuthorization is ConnectionAuthorization previous)
            await realtimeConnections.NotifyDeviceRoutingAsync(previous.UserId, database, _clock.GetUtcNow());
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Admits bounded work using the connection's verified immutable identity before durable authentication.</summary>
    internal IDisposable AcquireCommandAdmission(string method)
    {
        if (!protection.TryConsume("hub.connection-command", Context.ConnectionId, 240, 120))
            throw RateLimited();
        var current = GetConnectionAuthorization();
        var (category, burst, perSecond) = method switch
        {
            nameof(SendMessage) or nameof(EditMessage) or nameof(DeleteMessage) or nameof(AddReaction) or
                nameof(RemoveReaction) => ("write", 120, 20d),
            nameof(Typing) or nameof(Heartbeat) or nameof(HeartbeatChannels) or nameof(ReportActivity) or
                nameof(SetGameActivity) => ("presence", 240, 60d),
            _ => ("control", 120, 30d)
        };
        var profilePolicy = category == "write" ? "profile.write" : "hub.profile-" + category;
        if (!protection.TryConsume(profilePolicy, current.UserId.ToString("D"), burst, perSecond) ||
            !protection.TryConsume("hub.session-" + category, current.SessionId.ToString("D"), burst, perSecond))
            throw RateLimited();
        var concurrentLimit = category == "write" ? 32 : 64;
        return protection.TryEnter("hub.active-" + category, current.UserId.ToString("D"), 8, concurrentLimit)
               ?? throw RateLimited();
    }

    private static HubException RateLimited()
    {
        return new HubException($"{ApiErrorCodes.RateLimited}: Try again after the indicated delay.");
    }

    private static HubException InvalidQuickNotification()
    {
        return new HubException($"{ApiErrorCodes.InvalidRequest}: The quick notification is invalid.");
    }

    private static HubException ForbiddenQuickNotification()
    {
        return new HubException($"{ApiErrorCodes.Forbidden}: The voice invitation is not allowed.");
    }

    /// <summary>Releases socket admission exactly once after a failed handshake or disconnect.</summary>
    private sealed class ConnectionLeases(IDisposable global) : IDisposable
    {
        private IDisposable? _global = global;
        public IDisposable? User { get; set; }
        public IDisposable? Session { get; set; }

        public void Dispose()
        {
            var globalLease = Interlocked.Exchange(ref _global, null);
            if (globalLease is null) return;
            Session?.Dispose();
            User?.Dispose();
            globalLease.Dispose();
        }
    }

    /// <summary>Publishes only the current connection's validated game activity and renews its short lease.</summary>
    public async Task SetGameActivity(UpdateGameActivityRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: A request identity is required.");
        var principal = await AuthenticateAsync();
        try
        {
            var change = gameActivities.Update(Context.ConnectionId, principal.UserId, principal.SessionId,
                request.Activity);
            if (change is not null)
            {
                await profilePublisher.PublishAsync(change, Context.ConnectionAborted);
                gameActivities.Acknowledge(change);
            }
        }
        catch (ProfileException exception)
        {
            throw new HubException($"{exception.Code}: {exception.Message}");
        }
        catch (ArgumentException exception)
        {
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: {exception.Message}");
        }
    }

    public async Task<SubscriptionResult> SubscribeChannel(SubscribeChannelRequest request)
    {
        return (await SubscribeChannels([request]))[0];
    }

    /// <summary>Establishes readable channel subscriptions in one transport round trip; replay is requested separately.</summary>
    public async Task<IReadOnlyList<SubscriptionResult>> SubscribeChannels(
        IReadOnlyList<SubscribeChannelRequest> requests)
    {
        if (requests is null || requests.Count > 4096)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The subscription batch is invalid.");
        foreach (var request in requests)
        {
            if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty)
                throw new HubException($"{ApiErrorCodes.InvalidRequest}: The subscription request is invalid.");
            if (request.AfterSequence < 0)
                throw new HubException($"{ApiErrorCodes.InvalidCursor}: The subscription cursor is invalid.");
        }

        var channelIds = requests.Select(request => request.ChannelId).Distinct().ToArray();
        EnsurePresenceRequestRate();
        EnsurePresenceWork(channelIds.Length);
        var principal = await AuthenticateAsync();
        var channels = await textChannels.GetChannelsAsync(principal.UserId, channelIds, Context.ConnectionAborted);
        // Validate the entire snapshot before adding any subscriptions.
        foreach (var channelId in channelIds)
        {
            if (!channels.TryGetValue(channelId, out var channel) || !channel.CanRead)
                throw new HubException($"{ApiErrorCodes.Forbidden}: The channel is not readable.");
            if (!channel.SupportsSubscriptions)
                throw new HubException($"{ApiErrorCodes.InvalidRequest}: Only text channels support subscriptions.");
        }

        EnsurePresenceBatchRate();
        var added = new List<Guid>(channelIds.Length);
        try
        {
            subscriptions.SubscribeBatch(Context.ConnectionId, principal.UserId, principal.SessionId, channelIds, added);

            // An outbox dispatch can finish between the permission snapshot and registration.
            // Once subscribed, later events are covered by live delivery or by this replay boundary.
            var results = new List<SubscriptionResult>(channelIds.Length);
            foreach (var batch in channelIds.Chunk(400))
            {
                var boundaries = await database.Channels.AsNoTracking()
                    .Where(channel => Enumerable.Contains(batch, channel.Id))
                    .Select(channel => new { channel.Id, channel.EventSequence })
                    .ToDictionaryAsync(channel => channel.Id, channel => channel.EventSequence, Context.ConnectionAborted);
                foreach (var channelId in batch)
                {
                    if (!boundaries.TryGetValue(channelId, out var sequence))
                        throw new HubException($"{ApiErrorCodes.Forbidden}: The channel is not readable.");
                    var channel = channels[channelId];
                    results.Add(new SubscriptionResult(new ChannelSubscriptionDto(channelId, true, sequence,
                        new PermissionSnapshot(channelId, ToContractPermissions(channel.Permissions), channel.Version))));
                }
            }
            return results;
        }
        catch
        {
            foreach (var channelId in added) subscriptions.Unsubscribe(Context.ConnectionId, channelId);
            throw;
        }
    }

    public async Task<SubscriptionResult> UnsubscribeChannel(UnsubscribeChannelRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The subscription request is invalid.");
        await AuthenticateAsync();
        subscriptions.Unsubscribe(Context.ConnectionId, request.ChannelId);
        return new SubscriptionResult(new ChannelSubscriptionDto(request.ChannelId, false, 0,
            new PermissionSnapshot(request.ChannelId, ChannelPermission.None, 0)));
    }

    public async Task<EditMessageResult> EditMessage(EditMessageRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty ||
            request.MessageId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The edit request is invalid.");
        var principal = await AuthenticateAsync();
        var result = await textChannels.EditMessageAsync(principal, request.RequestId, request.ChannelId,
            request.MessageId, request.ExpectedVersion, request.Content,
            cancellationToken: Context.ConnectionAborted, removedAttachmentIds: request.RemovedAttachmentIds);
        return new EditMessageResult(ChannelContractMapper.ToContract(result.Message));
    }

    public async Task<DeleteMessageResult> DeleteMessage(DeleteMessageRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty ||
            request.MessageId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The delete request is invalid.");
        var principal = await AuthenticateAsync();
        var result = await textChannels.DeleteMessageAsync(principal, request.RequestId, request.ChannelId,
            request.MessageId, request.ExpectedVersion, request.Moderator, Context.ConnectionAborted);
        return new DeleteMessageResult(ChannelContractMapper.ToContract(result.Message));
    }

    public async Task<ReactionMutationResult> AddReaction(Guid channelId, Guid messageId, ReactionRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The reaction request is invalid.");
        var principal = await AuthenticateAsync();
        var result = await textReactions.AddAsync(principal, request.RequestId, channelId, messageId,
            request.Emoji, request.ExpectedMessageVersion, Context.ConnectionAborted);
        return ChannelContractMapper.ToContract(result);
    }

    public async Task<ReactionMutationResult> RemoveReaction(Guid channelId, Guid messageId, ReactionRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The reaction request is invalid.");
        var principal = await AuthenticateAsync();
        var result = await textReactions.RemoveAsync(principal, request.RequestId, channelId, messageId,
            request.Emoji, request.ExpectedMessageVersion, Context.ConnectionAborted);
        return ChannelContractMapper.ToContract(result);
    }

    public async Task<TypingEvent> Typing(TypingRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The typing request is invalid.");
        EnsurePresenceRequestRate();
        var principal = await AuthenticateAsync();
        var typingChannel =
            await textChannels.GetChannelAsync(principal.UserId, request.ChannelId, Context.ConnectionAborted);
        if (typingChannel is null || (typingChannel.Type is not (TextChannelKind.Text or TextChannelKind.ForumPost) &&
                                      !typingChannel.IsTemporary) ||
            !typingChannel.CanRead || !typingChannel.CanSend)
            throw new HubException($"{ApiErrorCodes.Forbidden}: Typing is not allowed in this channel.");
        EnsurePresenceRate(request.ChannelId);
        var now = _clock.GetUtcNow();
        var expires = now.AddSeconds(5);
        var displayName = await authorization.GetDisplayNameAsync(principal.UserId, Context.ConnectionAborted) ??
                          string.Empty;
        var evt = new TypingEvent(Guid.NewGuid(), request.ChannelId, now.ToUnixTimeMilliseconds(),
            principal.UserId,
            displayName, request.IsTyping, expires);
        botTyping?.Observe(evt);
        var clients = new List<string>();
        var candidates = subscriptions.GetSubscribers(request.ChannelId);
        var admission = await audience.CheckAsync(
            (RealtimeAudienceSession[])[.. candidates.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))],
            [request.ChannelId], Context.ConnectionAborted);
        foreach (var subscriber in RealtimeAudienceConnections.Current(subscriptions, candidates, admission))
        {
            var subscriberPermissions = admission.GetPermissions(subscriber.UserId, request.ChannelId);
            if ((subscriberPermissions.Permissions & Permission.ViewChannel) == Permission.ViewChannel)
                clients.Add(subscriber.ConnectionId);
            else subscriptions.Unsubscribe(subscriber.ConnectionId, request.ChannelId);
        }

        // Use the untyped proxy to propagate cancellation into backpressure waits.
        await ((Hub)this).Clients.Clients(clients).SendAsync(nameof(IAppClient.Typing), evt,
            Context.ConnectionAborted);
        return evt;
    }

    public async Task Heartbeat(HeartbeatRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The heartbeat request is invalid.");
        EnsurePresenceRequestRate();
        EnsurePresenceWork(1);
        var principal = await AuthenticateAsync();
        var heartbeatChannel =
            await textChannels.GetChannelAsync(principal.UserId, request.ChannelId, Context.ConnectionAborted);
        if (heartbeatChannel is not { SupportsSubscriptions: true, CanRead: true })
        {
            subscriptions.Unsubscribe(Context.ConnectionId, request.ChannelId);
            throw new HubException($"{ApiErrorCodes.Forbidden}: The channel is not readable for text presence.");
        }

        var renewal = subscriptions.TryRenewPresence(Context.ConnectionId, request.ChannelId, true);
        var error = renewal switch
        {
            PresenceRenewalResult.NotSubscribed => $"{ApiErrorCodes.SubscriptionRequired}: The channel is not subscribed.",
            PresenceRenewalResult.RateLimited => $"{ApiErrorCodes.TypingRateLimited}: Presence updates are rate limited.",
            _ => null
        };
        if (error is not null) throw new HubException(error);
    }

    /// <summary>Renews authorized text subscriptions using one authentication and one batch permission snapshot.</summary>
    public async Task<IReadOnlyList<ChannelHeartbeatStatus>> HeartbeatChannels(IReadOnlyList<Guid> channelIds)
    {
        if (channelIds is null || channelIds.Count > 4096 || channelIds.Any(id => id == Guid.Empty))
            throw new HubException($"{ApiErrorCodes.InvalidRequest}: The heartbeat batch is invalid.");
        var distinctIds = channelIds.Distinct().ToArray();
        EnsurePresenceRequestRate();
        EnsurePresenceWork(distinctIds.Length);
        var principal = await AuthenticateAsync();
        var readable = (await textChannels.GetChannelsAsync(principal.UserId, distinctIds, Context.ConnectionAborted))
            .Values.Where(channel => channel is { SupportsSubscriptions: true, CanRead: true })
            .Select(channel => channel.Id)
            .ToHashSet();
        var results = new List<ChannelHeartbeatStatus>();
        EnsurePresenceBatchRate();
        foreach (var channelId in distinctIds)
            if (!readable.Contains(channelId))
            {
                subscriptions.Unsubscribe(Context.ConnectionId, channelId);
                results.Add(new ChannelHeartbeatStatus(channelId, ApiErrorCodes.Forbidden));
            }
            else
            {
                var renewal = subscriptions.TryRenewPresence(Context.ConnectionId, channelId);
                results.Add(renewal switch
                {
                    PresenceRenewalResult.Renewed => new ChannelHeartbeatStatus(channelId),
                    PresenceRenewalResult.NotSubscribed => new ChannelHeartbeatStatus(channelId,
                        ApiErrorCodes.SubscriptionRequired),
                    _ => new ChannelHeartbeatStatus(channelId, ApiErrorCodes.TypingRateLimited)
                });
            }

        return results;
    }

    public async Task<SendMessageResult> SendMessage(SendMessageRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty ||
            request.ClientMessageId == Guid.Empty)
            throw new HubException($"{ApiErrorCodes.MessageInvalid}: The message request is invalid.");

        var principal = await AuthenticateAsync();
        var result = await textChannels.SendMessageAsync(
            principal, request.ChannelId, request.ClientMessageId, request.Content, request.AttachmentIds,
            cancellationToken: Context.ConnectionAborted, replyToMessageId: request.ReplyToMessageId,
            voiceDurationMilliseconds: request.Voice?.DurationMilliseconds);
        var dto = ChannelContractMapper.ToContract(result.Message);
        return new SendMessageResult(dto);
    }

    private async Task<SessionPrincipal> AuthenticateAsync()
    {
        var current = GetConnectionAuthorization();
        var principal = await AuthenticateTokenAsync(current.SessionToken);
        if (principal.UserId != current.UserId || principal.SessionId != current.SessionId)
            throw new HubException($"{ApiErrorCodes.Forbidden}: The connection identity cannot be changed.");
        return principal;
    }

    private ConnectionAuthorization GetConnectionAuthorization()
    {
        return Context.Items.TryGetValue(AuthorizationKey, out var value) &&
               value is ConnectionAuthorization connectionAuthorization
            ? connectionAuthorization
            : throw new HubException($"{ApiErrorCodes.SessionExpired}: The connection is not authenticated.");
    }

    private async Task<SessionPrincipal> AuthenticateTokenAsync(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new HubException($"{ApiErrorCodes.SessionExpired}: The session credential is expired or invalid.");
        return await HubSessionAuthentication.AuthenticateAsync(Context, sessions, protection, accessToken);
    }

    /// <summary>Retains the authenticated identity and its session key for the lifetime of the connection.</summary>
    private sealed class ConnectionAuthorization(SessionPrincipal principal, string sessionToken)
    {
        public Guid UserId { get; } = principal.UserId;
        public Guid SessionId { get; } = principal.SessionId;
        public string SessionToken { get; } = sessionToken;
    }

    private static ChannelPermission ToContractPermissions(
        Permission permissions)
    {
        return (ChannelPermission)(long)permissions;
    }

    private void EnsurePresenceRate(Guid channelId)
    {
        if (!subscriptions.TryAcquirePresenceSlot(Context.ConnectionId, channelId))
            throw new HubException($"{ApiErrorCodes.TypingRateLimited}: Presence updates are rate limited.");
    }

    private void EnsurePresenceRequestRate()
    {
        if (!subscriptions.TryAcquirePresenceRequest(Context.ConnectionId))
            throw new HubException($"{ApiErrorCodes.TypingRateLimited}: Presence updates are rate limited.");
    }

    private void EnsurePresenceWork(int channelCount)
    {
        if (!subscriptions.TryAcquirePresenceWork(Context.ConnectionId, channelCount))
            throw new HubException($"{ApiErrorCodes.TypingRateLimited}: Presence updates are rate limited.");
    }

    private void EnsurePresenceBatchRate()
    {
        if (!subscriptions.TryAcquirePresenceBatch(Context.ConnectionId))
            throw new HubException($"{ApiErrorCodes.TypingRateLimited}: Presence updates are rate limited.");
    }
}
