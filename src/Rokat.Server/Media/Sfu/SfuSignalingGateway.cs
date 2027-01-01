using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Media;
using Rokat.Server.Security;

namespace Rokat.Server.Media.Sfu;

/// <summary>Authenticates Rokat media admissions and relays signaling into bounded logical SFU rooms.</summary>
public sealed partial class SfuSignalingGateway(
    SfuGatewayOptions options,
    SfuRoomRegistry room,
    SfuIceServers iceServers,
    MediaSignalingAuthorization authorization,
    IMediaSignalingAdmissionStore admissions,
    ApiProtection protection,
    IHostApplicationLifetime application,
    ILogger<SfuSignalingGateway> logger)
{
    private const int MaximumOfferBytes = 256 * 1024;
    private const int MaximumControlBytes = 4096;
    private static readonly TimeSpan UpstreamControlTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/sfu/rtc", (HttpContext context, SfuSignalingGateway gateway) =>
            gateway.HandleAsync(context)).AllowAnonymous();
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!options.Enabled || !context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = options.Enabled ? StatusCodes.Status400BadRequest : StatusCodes.Status404NotFound;
            return;
        }

        var token = ReadBearer(context);
        if (token.Length == 0)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var clientKey = ApiProtection.ClientKey(context);
        if (!protection.TryConsume("media.handshake.ip", clientKey, 240, 60))
        {
            await ApiProtection.RejectAsync(context).ConfigureAwait(false);
            return;
        }

        MediaSignalingPermit permit;
        using (var handshake = protection.TryEnter("media.handshake-authorization", clientKey, 32, 128))
        {
            if (handshake is null)
            {
                await ApiProtection.RejectAsync(context).ConfigureAwait(false);
                return;
            }
            try
            {
                permit = await authorization.AuthorizeAsync(token, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or MediaAccessException or
                                                  SessionRevokedException or SessionExpiredException or
                                                  TextChannelException)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        if (!protection.TryConsume("media.handshake.profile", permit.UserId.ToString("D"), 120, 20) ||
            !protection.TryConsume("media.handshake.session", permit.AuthSessionId.ToString("D"), 120, 20))
        {
            await ApiProtection.RejectAsync(context).ConfigureAwait(false);
            return;
        }

        if (permit.Access is not { } access || access.BotInstallationId.HasValue != permit.IsBot ||
            permit.IsBot && (access.Sources & ~MediaPublishSources.Microphone) != MediaPublishSources.None ||
            access.Identity.Length is 0 or > 256)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var profileRelay = protection.TryEnter("media.profile-relays", permit.UserId.ToString("D"), 8, 2048);
        using var sessionRelay = protection.TryEnter("media.session-relays", permit.AuthSessionId.ToString("D"), 4, 2048);
        using var botRelay = permit.IsBot
            ? protection.TryEnter("media.bot-relays", permit.UserId.ToString("D"), 8, 512)
            : null;
        if (profileRelay is null || sessionRelay is null || permit.IsBot && botRelay is null)
        {
            await ApiProtection.RejectAsync(context).ConfigureAwait(false);
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            permit.Revoked, application.ApplicationStopping);
        var sessionToken = lifetime.Token;
        var peer = await ReservePeerAsync(context, room, access, sessionToken).ConfigureAwait(false);
        if (peer is null) return;

        using var upstream = new ClientWebSocket();
        Task? upstreamReceiver = null;
        TurnRenewals? renewals = null;
        WebSocket? downstream = null;
        try
        {
            // A release and a revocation can race. Always unwind a slot won by the release.
            if (sessionToken.IsCancellationRequested)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            handshake.CancelAfter(TimeSpan.FromSeconds(20));
            downstream = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            var clientIce = iceServers.Create(permit.UserId);
            await SendJsonAsync(downstream, new SlotAssignment(peer.Slot, room.RoomCapacity, options.SourceCount,
                    clientIce.IceServers, clientIce.IceTransportPolicy), handshake.Token)
                .ConfigureAwait(false);
            var offerBytes = await ReceiveMessageAsync(downstream, MaximumOfferBytes, handshake.Token).ConfigureAwait(false);
            if (offerBytes is null) return;
            var offer = CreateSfuOffer(offerBytes, peer, permit.UserId);

            upstream.Options.Proxy = null;
            upstream.Options.SetRequestHeader("Authorization", "Bearer " + options.SfuBearerToken);
            var upstreamUrl = new UriBuilder(options.SfuUrl) { Query = "gateway=1" }.Uri;
            await upstream.ConnectAsync(upstreamUrl, handshake.Token).ConfigureAwait(false);

            await upstream.SendAsync(JsonSerializer.SerializeToUtf8Bytes(offer, JsonOptions),
                WebSocketMessageType.Text, true, handshake.Token).ConfigureAwait(false);
            var answerBytes = await ReceiveMessageAsync(upstream, MaximumOfferBytes, handshake.Token).ConfigureAwait(false);
            if (answerBytes is null) throw new WebSocketException("The SFU closed before answering the offer.");

            await downstream.SendAsync(answerBytes, WebSocketMessageType.Text, true, handshake.Token)
                .ConfigureAwait(false);
            if (offer.Trickle)
                await ExchangeIceCandidatesAsync(downstream, upstream, handshake.Token).ConfigureAwait(false);

            const MediaPublishSources initialSources = MediaPublishSources.None;
            // The gateway-mode SFU activates the slot with all publications disabled.
            var upstreamResponses = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            var scopes = context.RequestServices.GetRequiredService<IServiceScopeFactory>();
            renewals = new TurnRenewals(peer, permit, logger, sessionToken,
                ct => AuthorizeRenewalAsync(scopes, permit, ct),
                (payload, ct) => upstream.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, ct).AsTask());
            upstreamReceiver = ReceiveUpstreamMessagesAsync(upstream, upstreamResponses.Writer, renewals, lifetime.Token);
            peer.Attach(sources => RunWithUpstreamFailureCloseAsync(peer,
                    () => SetUpstreamSourcesAsync(upstream, upstreamResponses.Reader, peer, sources,
                        sessionToken)),
                initialSources, () =>
                {
                    downstream.Abort();
                    upstream.Abort();
                    lifetime.Cancel();
                }, (payload, ct) => downstream.State == WebSocketState.Open
                    ? downstream.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, ct).AsTask()
                    : Task.CompletedTask,
                () => NotifyPublishedChangedAsync(peer, sessionToken));

            await admissions.SynchronizePeerAsync(peer.Identity, peer.RoomName, peer.ConnectionId, handshake.Token)
                .ConfigureAwait(false);
            await RelayControlsUntilClosedAsync(downstream, upstream, peer, permit, upstreamResponses.Reader,
                upstreamReceiver, renewals, scopes, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            downstream?.Abort();
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or JsonException or
                                              InvalidDataException or MediaAccessException or UnauthorizedAccessException or
                                              InvalidOperationException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("SFU media signaling ended. RequestId={RequestId} Failure={Failure}",
                    context.TraceIdentifier, exception.GetType().Name);
            if (downstream?.State == WebSocketState.Open)
                downstream.Abort();
        }
        finally
        {
            var wasConnected = peer.Connected;
            var sendsDrained = peer.DetachAsync();
            try
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                upstream.Abort();
                if (renewals is not null) await renewals.Completion.ConfigureAwait(false);
                await peer.RunControlAsync(static () => Task.CompletedTask, CancellationToken.None)
                    .ConfigureAwait(false);
                if (upstreamReceiver is not null)
                {
                    try
                    {
                        await upstreamReceiver.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                    }
                    catch (Exception exception)
                    {
                        if (logger.IsEnabled(LogLevel.Debug))
                            logger.LogDebug("SFU signaling receive loop ended. RequestId={RequestId} Failure={Failure}",
                                context.TraceIdentifier, exception.GetType().Name);
                    }
                }
                upstream.Dispose();
                await sendsDrained.ConfigureAwait(false);
                room.Release(peer);
                downstream?.Dispose();
            }
            if (wasConnected)
            {
                using var rosterDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await BroadcastRosterAsync(peer, rosterDeadline.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is WebSocketException or OperationCanceledException) { }
            }
        }
    }

    /// <summary>Waits for a retiring slot and rejects expired or revoked handshakes before the upgrade.</summary>
    internal static async Task<SfuPeer?> ReservePeerAsync(HttpContext context, SfuRoomRegistry registry,
        MediaSessionAccess access, CancellationToken sessionToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var peer = await registry.ReserveAfterClosingAsync(access, deadline.Token).ConfigureAwait(false);
            if (peer is not null) return peer;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Cancellation before the WebSocket upgrade is an admission denial.
        }
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return null;
    }

    private static async Task ExchangeIceCandidatesAsync(WebSocket downstream, WebSocket upstream,
        CancellationToken cancellationToken)
    {
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var outgoing = RelayIceCandidatesAsync(downstream, upstream, exchange.Token);
        var incoming = RelayIceCandidatesAsync(upstream, downstream, exchange.Token);
        var first = await Task.WhenAny(outgoing, incoming).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully) await exchange.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(outgoing, incoming).ConfigureAwait(false);
    }

    private static async Task RelayIceCandidatesAsync(WebSocket source, WebSocket target,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < 128; index++)
        {
            var message = await ReceiveMessageAsync(source, MaximumControlBytes, cancellationToken).ConfigureAwait(false);
            if (message is null) throw new WebSocketException("Signaling closed during ICE gathering.");
            var candidate = JsonSerializer.Deserialize<SfuIceCandidate>(message, JsonOptions);
            if (candidate is not { Type: "ice-candidate" } ||
                candidate.Candidate.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
                throw new InvalidDataException("Expected one ICE candidate.");
            await target.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
            if (candidate.Candidate.ValueKind == JsonValueKind.Null) return;
        }
        throw new InvalidDataException("ICE candidate limit exceeded.");
    }

    private static string ReadBearer(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var headerToken = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : string.Empty;
        var queryToken = context.Request.Query["access_token"].ToString();
        return headerToken.Length > 0 && queryToken.Length > 0 && headerToken != queryToken
            ? string.Empty
            : headerToken.Length > 0 ? headerToken : queryToken;
    }

    private static async Task<byte[]?> ReceiveMessageAsync(WebSocket socket, int maximumBytes,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
                message.Write(buffer, 0, result.Count);
                if (message.Length > maximumBytes) throw new InvalidDataException("Signaling message too large.");
                if (result.EndOfMessage)
                    return message.Length == message.Capacity ? message.GetBuffer() : message.ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static SfuOfferRequest CreateSfuOffer(byte[] bytes, SfuPeer peer, Guid turnAccountId)
    {
        var offer = JsonSerializer.Deserialize<ClientOffer>(bytes, JsonOptions);
        if (offer is null || offer.Slot != peer.Slot || string.IsNullOrWhiteSpace(offer.Offer))
            throw new InvalidDataException("The offer slot does not match the authenticated slot assignment.");
        var roomKey = peer.ChannelId.ToString("N") + "/" + peer.RoomName;
        return new SfuOfferRequest(peer.Slot, offer.Offer, peer.Epoch, roomKey, offer.Trickle, turnAccountId);
    }

    private static MediaControl? ParseControl(byte[] bytes)
    {
        var control = JsonSerializer.Deserialize<ControlCommand>(bytes, JsonOptions);
        if (control is not { Type: "publish" or "subscribe", Enabled: not null, Source: { } source } ||
            !TryGetSource(source, out _)) return null;
        if (control is { Type: "publish", Slot: not null } or { Type: "subscribe", Slot: null }) return null;
        if (control.Codec is not null &&
            (control is not { Type: "publish", Source: "screen", Enabled: true } ||
              control.Codec is not ("av1" or "h264"))) return null;
        if (control.SpatialLayer is { } spatial && (spatial is < 0 or > 2 ||
            control is not { Type: "subscribe", Source: "camera", Enabled: true })) return null;
        Guid? previewId = control is { Type: "publish", Source: "screen", Enabled: true } &&
                          control.ScreenPreviewId.ValueKind == JsonValueKind.String &&
                          control.ScreenPreviewId.TryGetGuid(out var id) && id != Guid.Empty ? id : null;
        return new MediaControl(control.Type, control.Source, control.Enabled, control.Slot, control.Identity,
            control.Width, control.Height, control.FramesPerSecond, control.TargetBitrateKbps, control.SpatialLayer,
            control.Codec, previewId);
    }

    private static bool IsSuccess(byte[] response)
    {
        using var json = JsonDocument.Parse(response);
        return json.RootElement.TryGetProperty("type", out var type) && type.GetString() is "publish" or "subscribe";
    }

    private static MediaPublishSources GetSource(string name) => TryGetSource(name, out var source) ? source :
        MediaPublishSources.None;

    private static bool TryGetSource(string name, out MediaPublishSources source)
    {
        source = name switch
        {
            "microphone" => MediaPublishSources.Microphone,
            "screen-audio" => MediaPublishSources.ScreenAudio,
            "screen" => MediaPublishSources.Screen,
            "camera" => MediaPublishSources.Camera,
            _ => MediaPublishSources.None
        };
        return source != MediaPublishSources.None;
    }

    private static Task SendJsonAsync<T>(WebSocket socket, T value, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), WebSocketMessageType.Text, true,
            cancellationToken);

    private static readonly (string Name, MediaPublishSources Flag)[] SupportedSources =
    [
        ("microphone", MediaPublishSources.Microphone),
        ("screen-audio", MediaPublishSources.ScreenAudio),
        ("screen", MediaPublishSources.Screen),
        ("camera", MediaPublishSources.Camera)
    ];

    private static bool IsVideoSource(string source) => source is "screen" or "camera";

    private sealed record SlotAssignment(int Slot, int RoomSize, int SourceCount,
        SfuIceServer[] IceServers, string IceTransportPolicy);
    private sealed record SignalingCommand(string Type, string? Offer, JsonElement IsMuted = default,
        long RequestId = 0, string? Relay = null);
    private sealed record SfuIceConfiguration(string Type, SfuIceServer[] IceServers,
        string IceTransportPolicy);
    private sealed record ClientOffer(int Slot, string Offer, bool Trickle = false);
    internal sealed record SfuOfferRequest(int Slot, string Offer, long Epoch, string RoomKey, bool Trickle,
        Guid TurnAccountId);
    private sealed record TurnRenewCommand(string Type, long RequestId, string Relay);
    private sealed record TurnRenewReply(string Type, long RequestId, string Status);
    private sealed record SfuIceCandidate(string Type, JsonElement Candidate);

    private sealed record ControlCommand(string Type, string Source, bool? Enabled, int? Slot = null,
        string? Identity = null, int? Width = null, int? Height = null, int? FramesPerSecond = null,
        int? TargetBitrateKbps = null, long? Epoch = null, int? SpatialLayer = null, string? Codec = null,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] JsonElement ScreenPreviewId = default);
    private sealed record ControlResponse(string Type, int? Slot = null, string? Source = null, bool? Enabled = null,
        string? Error = null);
    private sealed record MediaControl(string Type, string Source, bool? Enabled, int? Slot, string? Identity,
        int? Width, int? Height, int? FramesPerSecond, int? TargetBitrateKbps, int? SpatialLayer, string? Codec,
        Guid? ScreenPreviewId);
    private sealed record Roster(string Type, IReadOnlyList<RosterTrack> Tracks);
    private sealed record RosterTrack(int Slot, string Identity, string Source, long Epoch, int? Width = null,
        int? Height = null, int? FramesPerSecond = null, int? TargetBitrateKbps = null, string? Codec = null,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? IsMuted = null,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? ScreenPreview = null);
}
