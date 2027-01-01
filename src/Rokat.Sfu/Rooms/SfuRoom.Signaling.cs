using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Rokat.Sfu.Contracts;
using Rokat.Sfu.Serialization;
using Rokat.Sfu.Transport;

namespace Rokat.Sfu.Rooms;

/// <summary>Handles offers, ICE exchange, and peer media-control messages.</summary>
internal sealed partial class SfuRoom
{
    public async Task ServePeerAsync(WebSocket socket, CancellationToken requestCancellation,
        bool gatewayMode = false)
    {
        using var shutdownLinked = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation,
            _shutdown.Token);
        requestCancellation = shutdownLinked.Token;
        var offerRequest = await ReceiveOfferAsync(socket, gatewayMode, requestCancellation).ConfigureAwait(false);
        if (offerRequest is null)
        {
            await ReplyToCloseAsync(socket, requestCancellation).ConfigureAwait(false);
            return;
        }
        if (gatewayMode)
        {
            var logicalRoom = _root.AcquireLogicalRoom(offerRequest.RoomKey!);
            try
            {
                await logicalRoom.ServeReservedPeerAsync(socket, offerRequest, gatewayMode, requestCancellation)
                    .ConfigureAwait(false);
            }
            finally
            {
                await _root.ReleaseLogicalRoomAsync(logicalRoom).ConfigureAwait(false);
            }
            return;
        }

        await ServeReservedPeerAsync(socket, offerRequest, gatewayMode, requestCancellation)
            .ConfigureAwait(false);
    }

    private async Task ServeReservedPeerAsync(WebSocket socket, OfferRequest offerRequest,
        bool gatewayMode,
        CancellationToken requestCancellation)
    {
        var slot = await TryReserveSlotAsync(offerRequest.Slot, gatewayMode, requestCancellation).ConfigureAwait(false);
        if (slot is null)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable,
                "The requested slot is still in use.", requestCancellation).ConfigureAwait(false);
            return;
        }

        var handle = 0L;
        var published = false;

        try
        {
            handle = _pion.CreatePeer(_nativeRoomHandle, slot.Index, _slots.Length, _settings.SourceCount);
            _pion.RegisterPacketHandler(handle, HandlePacket);
            var trickle = gatewayMode && offerRequest.Trickle;
            var answer = PionNativeClient.AnswerOffer(handle, offerRequest.Offer, trickle);
            slot.Activate(handle, Interlocked.Increment(ref _nextIdentity), socket,
                gatewayMode ? offerRequest.Epoch : null);
            published = true;
            Interlocked.Decrement(ref _reservedPeers);
            Interlocked.Increment(ref _connectedPeers);

            var response = JsonSerializer.SerializeToUtf8Bytes(
                new OfferResponse(answer), SfuJsonContext.Default.OfferResponse);
            await socket.SendAsync(response, WebSocketMessageType.Text, true, requestCancellation)
                .ConfigureAwait(false);
            if (trickle) await ExchangeIceCandidatesAsync(socket, handle, requestCancellation).ConfigureAwait(false);
            await ReceiveControlUntilClosedAsync(socket, slot, handle, offerRequest.TurnAccountId, requestCancellation)
                .ConfigureAwait(false);
        }
        finally
        {
            if (published)
            {
                if (slot.Release(handle))
                {
                    Interlocked.Decrement(ref _connectedPeers);
                    try
                    {
                        ClosePeer(handle);
                    }
                    finally
                    {
                        slot.FinishRelease(handle);
                    }
                }
            }
            else
            {
                try
                {
                    if (handle > 0) ClosePeer(handle);
                }
                finally
                {
                    if (slot.CancelReservation()) Interlocked.Decrement(ref _reservedPeers);
                }
            }
        }
        await ReplyToCloseAsync(socket, requestCancellation).ConfigureAwait(false);
    }

    private static async Task<OfferRequest?> ReceiveOfferAsync(WebSocket socket,
        bool gatewayMode, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("The initial signaling message must be JSON text.");

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaximumOfferBytes)
                throw new InvalidDataException("The WebRTC offer is too large.");
            if (result.EndOfMessage) break;
        }

        return ParseOffer(message.ToArray(), gatewayMode);
    }

    internal static OfferRequest ParseOffer(byte[] data, bool gatewayMode)
    {
        var request = JsonSerializer.Deserialize(data, SfuJsonContext.Default.OfferRequest);
        if (request is null || request.Slot < 0 || string.IsNullOrWhiteSpace(request.Offer))
            throw new InvalidDataException("The initial message must contain a slot and offer.");
        if (!gatewayMode) return new OfferRequest(request.Slot, request.Offer);
        if (request.Epoch <= 0 || string.IsNullOrWhiteSpace(request.RoomKey) || request.RoomKey.Length > 512 ||
            request.TurnAccountId is not { } account || account == Guid.Empty)
            throw new InvalidDataException("A gateway offer requires a valid room key, epoch and TURN account.");
        return request;
    }

    private static async Task ExchangeIceCandidatesAsync(WebSocket socket, long handle, CancellationToken cancellationToken)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        var send = SendIceCandidatesAsync(socket, handle, handshake.Token);
        var receive = ReceiveIceCandidatesAsync(socket, handle, handshake.Token);
        var first = await Task.WhenAny(send, receive).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully) await handshake.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(send, receive).ConfigureAwait(false);
    }

    private static async Task SendIceCandidatesAsync(WebSocket socket, long handle, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = PionNativeClient.TakeIceCandidate(handle, buffer);
            if (read == 0)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var message = buffer.AsMemory(0, read);
            var finished = IceCandidateComplete(message.Span);
            await socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            if (finished) return;
        }
    }

    private static async Task ReceiveIceCandidatesAsync(WebSocket socket, long handle, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        for (var candidate = 0; candidate < 128; candidate++)
        {
            var length = 0;
            while (true)
            {
                if (length == buffer.Length) throw new InvalidDataException("Excessive ICE candidate size.");
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (result.MessageType != WebSocketMessageType.Text)
                    throw new InvalidDataException("Expected an ICE candidate message.");
                length += result.Count;
                if (result.EndOfMessage) break;
            }
            var finished = IceCandidateComplete(buffer.AsSpan(0, length));
            PionNativeClient.AddIceCandidate(handle, buffer.AsSpan(0, length));
            if (finished) return;
        }
        throw new InvalidDataException("ICE candidate limit exceeded.");
    }

    private static bool IceCandidateComplete(ReadOnlySpan<byte> value)
    {
        var command = JsonSerializer.Deserialize(value, SfuJsonContext.Default.IceCandidateSignal);
        if (command is not { Type: "ice-candidate" } ||
            command.Candidate.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            throw new InvalidDataException("Invalid ICE candidate message.");
        return command.Candidate.ValueKind == JsonValueKind.Null;
    }

    private async Task ReceiveControlUntilClosedAsync(WebSocket socket, PeerSlot peer, long handle, Guid? turnAccount,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        using var message = new MemoryStream();
        var lastRestart = 0L;
        var lastTurnRenewal = 0L;
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Text)
            {
                if (!await DrainMessageAsync(socket, result.EndOfMessage, buffer, cancellationToken).ConfigureAwait(false))
                    break;
                await SendInvalidCommandAsync(socket, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (message.Length + result.Count > MaximumOfferBytes)
            {
                message.SetLength(0);
                if (!await DrainMessageAsync(socket, result.EndOfMessage, buffer, cancellationToken).ConfigureAwait(false))
                    break;
                await SendInvalidCommandAsync(socket, cancellationToken).ConfigureAwait(false);
                continue;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            try
            {
                var data = message.GetBuffer().AsSpan(0, (int)message.Length);
                var restart = peer.Epoch > 0
                    ? JsonSerializer.Deserialize(data, SfuJsonContext.Default.IceRestartRequest)
                    : null;
                if (restart is { Type: "ice-restart" })
                {
                    string? answer = null;
                    if (restart.Offer is { Length: > 0 } offer && peer.Handle == handle &&
                        (lastRestart == 0 || Stopwatch.GetElapsedTime(lastRestart) >= TimeSpan.FromSeconds(5)))
                    {
                        lastRestart = Stopwatch.GetTimestamp();
                        try { answer = PionNativeClient.AnswerOffer(handle, offer); }
                        catch (InvalidOperationException) { }
                    }
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(
                            new IceRestartResponse("ice-restart", answer), SfuJsonContext.Default.IceRestartResponse),
                        WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                    if (answer is null) return;
                    continue;
                }
                if (restart is { Type: "turn-renew" } && data.Length <= 4096)
                {
                    var request = JsonSerializer.Deserialize(data, SfuJsonContext.Default.TurnRenewRequest);
                    if (request is not { RequestId: > 0 })
                    {
                        await SendInvalidCommandAsync(socket, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    var status = "unsupported";
                    if (turnAccount is { } account && peer.Epoch > 0 && peer.Handle == handle)
                    {
                        status = "retry";
                        if (IsTurnRelayAddress(request.Relay) && (lastTurnRenewal == 0 ||
                            Stopwatch.GetElapsedTime(lastTurnRenewal) >= TimeSpan.FromSeconds(2)))
                        {
                            lastTurnRenewal = Stopwatch.GetTimestamp();
                            status = PionNativeClient.RenewTurn(handle, account, request.Relay!) switch
                            {
                                1 => "renewed",
                                -1 => "unsupported",
                                _ => "retry"
                            };
                        }
                    }
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(
                            new TurnRenewResponse("turn-renew", request.RequestId, status),
                            SfuJsonContext.Default.TurnRenewResponse),
                        WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var command = data.Length <= 4096
                    ? JsonSerializer.Deserialize(data, SfuJsonContext.Default.MediaControlCommand)
                    : null;
                if (!TryApplyControl(peer, handle, command))
                    await SendInvalidCommandAsync(socket, cancellationToken).ConfigureAwait(false);
                else
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(
                            new MediaControlResponse(command!.Type!, command.Slot, command.Source, command.Enabled),
                            SfuJsonContext.Default.MediaControlResponse),
                        WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                await SendInvalidCommandAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                message.SetLength(0);
            }
        }
    }

    internal static bool IsTurnRelayAddress(string? relay) =>
        relay is { Length: >= 9 and <= 21 } && IPEndPoint.TryParse(relay, out var endpoint) &&
        endpoint.AddressFamily == AddressFamily.InterNetwork && endpoint.Port > 0 && endpoint.ToString() == relay;

    private bool TryApplyControl(PeerSlot peer, long handle, MediaControlCommand? command)
    {
        if (command?.Enabled is not { } enabled || command.Source is null) return false;
        var source = command.Source switch
        {
            "microphone" => 0,
            "screen-audio" when _settings.SourceCount > 1 => 1,
            "screen" when _settings.SourceCount > 2 => 2,
            "camera" when _settings.Profile == "media" => 3,
            _ => -1
        };
        if (source < 0) return false;
        if (command.Codec is not null && (source != 2 || command.Type != "publish" || !enabled ||
                                         command.Codec is not ("av1" or "h264"))) return false;
        ScreenVideoCodec? screenCodec = command.Codec switch
        {
            "av1" => ScreenVideoCodec.Av1,
            "h264" => ScreenVideoCodec.H264,
            _ => null
        };

        if (command is { Type: "publish", Slot: null })
        {
            var targetKbps = source == 2 && enabled ? command.TargetBitrateKbps : null;
            if (targetKbps is < 1 or > 25_000 ||
                screenCodec is { } selectedCodec && !PionNativeClient.SetScreenCodec(handle, selectedCodec))
                return false;
            if (!peer.TrySetPublication(handle, source, enabled, targetKbps, screenCodec)) return false;
            if (source >= 2 && enabled) RequestVideoKeyframeIfViewed(peer.Index, source, null, 0, "publicationStarted");
            return true;
        }
        if (command is not { Type: "subscribe", Slot: { } publisherSlot } ||
            (uint)publisherSlot >= (uint)_slots.Length || publisherSlot == peer.Index)
            return false;

        if (enabled && peer.EpochBound && command.Epoch != _slots[publisherSlot].Epoch) return false;
        if (command.SpatialLayer is { } spatial && (source != 3 || !enabled || spatial is < 0 or > 2))
            return false;
        if (!peer.TrySetSubscription(handle, publisherSlot, source, enabled, command.Epoch ?? 0,
                command.SpatialLayer ?? 2)) return false;
        if (source >= 2 && enabled) RequestVideoKeyframeIfViewed(publisherSlot, source, peer, handle, "subscriberJoined");
        return true;
    }

    private static readonly ReadOnlyMemory<byte> InvalidCommandResponse = JsonSerializer.SerializeToUtf8Bytes(
        new MediaControlResponse("error", null, null, null, "invalid-command"),
        SfuJsonContext.Default.MediaControlResponse);

    private static ValueTask SendInvalidCommandAsync(WebSocket socket, CancellationToken cancellationToken) =>
        socket.SendAsync(InvalidCommandResponse, WebSocketMessageType.Text, true, cancellationToken);

    private static async Task<bool> DrainMessageAsync(WebSocket socket, bool alreadyEnded, byte[] buffer,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            if (alreadyEnded) return true;
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return false;
            alreadyEnded = result.EndOfMessage;
        }
    }

    private static async Task ReplyToCloseAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        if (socket.State == WebSocketState.CloseReceived)
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, cancellationToken)
                .ConfigureAwait(false);
    }

}
