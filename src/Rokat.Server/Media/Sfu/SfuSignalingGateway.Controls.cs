using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Rokat.Application.Media;
using Rokat.Domain.Media;

namespace Rokat.Server.Media.Sfu;

public sealed partial class SfuSignalingGateway
{
    private async Task RelayControlsUntilClosedAsync(WebSocket downstream, WebSocket upstream, SfuPeer peer,
        MediaSignalingPermit initialPermit, ChannelReader<byte[]> upstreamResponses, Task upstreamReceiver,
        TurnRenewals renewals, IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        var controls = RelayControlsAndRosterAsync(downstream, upstream, peer, initialPermit, upstreamResponses,
            renewals, scopes, cancellationToken);
        var first = await Task.WhenAny(controls, upstreamReceiver).ConfigureAwait(false);
        if (first == upstreamReceiver && !cancellationToken.IsCancellationRequested)
            peer.CloseConnection();

        await controls.ConfigureAwait(false);
    }

    private async Task RelayControlsAndRosterAsync(WebSocket downstream, WebSocket upstream, SfuPeer peer,
        MediaSignalingPermit initialPermit, ChannelReader<byte[]> upstreamResponses,
        TurnRenewals renewals, IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        await BroadcastRosterAsync(peer, cancellationToken).ConfigureAwait(false);
        await RelayControlsAsync(downstream, upstream, peer, initialPermit, upstreamResponses, renewals, scopes, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RelayControlsAsync(WebSocket downstream, WebSocket upstream, SfuPeer peer,
        MediaSignalingPermit initialPermit, ChannelReader<byte[]> upstreamResponses,
        TurnRenewals renewals, IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        await using var previews = new SfuScreenPreviewWorker(room, scopes, peer, logger, cancellationToken);
        var lastIceConfig = 0L;
        while (downstream.State == WebSocketState.Open)
        {
            var message = await ReceiveMessageAsync(downstream, MaximumOfferBytes, cancellationToken)
                .ConfigureAwait(false);
            if (message is null) return;
            if (!protection.TryConsume(initialPermit.IsBot ? "media.bot-signaling" : "media.sfu-signaling",
                    initialPermit.UserId.ToString("D"), 512, 128))
                throw new MediaAccessException("Forbidden");
            var signaling = JsonSerializer.Deserialize<SignalingCommand>(message, JsonOptions);
            if (signaling is { Type: "ice-config" or "ice-restart" }) renewals.PrioritizeRecovery();
            if (signaling is { Type: "screen-preview-request" or "screen-preview-frame" or "screen-preview-part" })
            {
                previews.TryQueue(message, signaling.Type);
                continue;
            }
            switch (signaling)
            {
                case { Type: "turn-renew" }:
                    if (message.Length > MaximumControlBytes || signaling.RequestId <= 0 ||
                        !IsTurnRelayAddress(signaling.Relay)) return;
                    if (!renewals.TryStart(signaling.RequestId, signaling.Relay!))
                        await SendTurnResultAsync(peer, signaling.RequestId, "retry",
                            cancellationToken).ConfigureAwait(false);
                    continue;
                case { Type: "ice-config" }:
                    {
                        if (message.Length > MaximumControlBytes ||
                            lastIceConfig != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastIceConfig) < TimeSpan.FromSeconds(2))
                            return;
                        var access = await admissions.AuthorizeSignalingAsync(initialPermit.Identity, initialPermit.RoomName,
                            cancellationToken).ConfigureAwait(false);
                        if (access.Access.ChannelId != peer.ChannelId) return;
                        lastIceConfig = System.Diagnostics.Stopwatch.GetTimestamp();
                        var configuration = iceServers.Create(initialPermit.UserId);
                        var iceResponse = new SfuIceConfiguration("ice-config", configuration.IceServers,
                            configuration.IceTransportPolicy);
                        await peer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(iceResponse, JsonOptions), cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }
                case { Type: "ice-restart" }:
                    {
                        var access = await admissions.AuthorizeSignalingAsync(initialPermit.Identity, initialPermit.RoomName,
                            cancellationToken).ConfigureAwait(false);
                        if (access.Access.ChannelId != peer.ChannelId || signaling.Offer is not { Length: > 0 }) return;
                        var reply = await peer.RunControlAsync(
                            () => RunWithUpstreamFailureCloseAsync(peer, async () =>
                            {
                                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                deadline.CancelAfter(UpstreamControlTimeout);
                                await upstream.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, deadline.Token)
                                    .ConfigureAwait(false);
                                return await ReadUpstreamResponseAsync(upstreamResponses, MaximumOfferBytes, deadline.Token)
                                    .ConfigureAwait(false);
                            }), cancellationToken).ConfigureAwait(false);
                        if (reply is null) return;
                        await peer.SendAsync(reply, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
            }
            if (message.Length > MaximumControlBytes) return;
            if (signaling is { Type: "microphone-state" })
            {
                if (signaling.IsMuted.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    var muted = signaling.IsMuted.GetBoolean();
                    var changed = await peer.RunControlAsync(
                        () => Task.FromResult(peer.TryRecordMicrophoneMute(muted)), cancellationToken)
                        .ConfigureAwait(false);
                    if (changed)
                        await BroadcastRosterAsync(peer, cancellationToken, sendVideoDemand: false)
                            .ConfigureAwait(false);
                }
                continue;
            }
            var control = ParseControl(message);
            if (control is null || !await AuthorizeControlAsync(control, peer, initialPermit, cancellationToken)
                    .ConfigureAwait(false))
            {
                await peer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(
                    new ControlResponse("error", Error: "invalid-command"), JsonOptions), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            var (publisherEpoch, viewEpoch) = control.Type == "subscribe" && control.Enabled!.Value
                ? GetSubscribedEpochs(peer, control)
                : (0L, 0L);
            if (publisherEpoch < 0)
            {
                await peer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(
                    new ControlResponse("error", Error: "invalid-command"), JsonOptions), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            var response = await peer.RunControlAsync(
                () => RunWithUpstreamFailureCloseAsync(peer, async () =>
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(UpstreamControlTimeout);
                    if (control.Type == "publish" && control.Enabled!.Value &&
                        !peer.IsAllowed(GetSource(control.Source)))
                        return JsonSerializer.SerializeToUtf8Bytes(
                            new ControlResponse("error", Error: "invalid-command"), JsonOptions);

                    var upstreamCommand = new ControlCommand(control.Type, control.Source, control.Enabled, control.Slot,
                        Width: control.Width, Height: control.Height, FramesPerSecond: control.FramesPerSecond,
                        TargetBitrateKbps: control.TargetBitrateKbps,
                        Epoch: publisherEpoch > 0 ? publisherEpoch : null, SpatialLayer: control.SpatialLayer,
                        Codec: control.Codec);
                    await upstream.SendAsync(JsonSerializer.SerializeToUtf8Bytes(upstreamCommand, JsonOptions),
                        WebSocketMessageType.Text, true, deadline.Token)
                        .ConfigureAwait(false);
                    var upstreamResponse = await ReadUpstreamResponseAsync(upstreamResponses, MaximumControlBytes,
                            deadline.Token)
                        .ConfigureAwait(false);
                    switch (control.Type)
                    {
                        case "publish" when IsSuccess(upstreamResponse):
                            peer.RecordPublished(GetSource(control.Source), control.Enabled!.Value, control.ScreenPreviewId);
                            if (control.Enabled.Value && IsVideoSource(control.Source))
                                peer.TrySetVideoMetadata(GetSource(control.Source), new VideoSourceMetadata(
                                    control.Width ?? 320, control.Height ?? 180, control.FramesPerSecond ?? 10,
                                    control.TargetBitrateKbps ?? 500, control.Codec ?? "av1"));
                            break;
                        case "subscribe" when IsVideoSource(control.Source) && IsSuccess(upstreamResponse):
                            peer.RecordVideoView(control.Slot!.Value, viewEpoch, GetSource(control.Source),
                                control.Enabled!.Value);
                            break;
                    }
                    return upstreamResponse;
                }), cancellationToken).ConfigureAwait(false);
            await peer.SendAsync(response, cancellationToken).ConfigureAwait(false);

            switch (control.Type)
            {
                case "publish" when IsSuccess(response):
                    await BroadcastRosterAsync(peer, cancellationToken).ConfigureAwait(false);
                    break;
                case "subscribe" when IsVideoSource(control.Source) && IsSuccess(response):
                    await BroadcastRosterAsync(peer, cancellationToken, sendRoster: false).ConfigureAwait(false);
                    break;
            }
        }
    }

    internal static bool IsTurnRelayAddress(string? relay) =>
        relay is { Length: >= 9 and <= 21 } && IPEndPoint.TryParse(relay, out var endpoint) &&
        endpoint.AddressFamily == AddressFamily.InterNetwork && endpoint.Port > 0 && endpoint.ToString() == relay;

    private async Task<bool> AuthorizeControlAsync(MediaControl control, SfuPeer peer,
        MediaSignalingPermit initialPermit, CancellationToken cancellationToken)
    {
        if (control.Type == "publish")
        {
            var fresh = await admissions.AuthorizeSignalingAsync(initialPermit.Identity, initialPermit.RoomName,
                cancellationToken).ConfigureAwait(false);
            var access = fresh.Access;
            peer.UpdateScreenPreviewAccess(access);
            var source = GetSource(control.Source);
            if (peer.IsBot && source != MediaPublishSources.Microphone) return false;
            if (!control.Enabled!.Value) return true;
            if ((access.Sources & source) != source) return false;
            if (!IsVideoSource(control.Source)) return true;

            var width = control.Width ?? 320;
            var height = control.Height ?? 180;
            var fps = control.FramesPerSecond ?? 10;
            var bitrate = control.TargetBitrateKbps ?? 500;
            if (width is < 1 or > 4096 || height is < 1 or > 2160 || fps is < 1 or > 60 ||
                bitrate is < 1 or > 25_000) return false;
            var ceiling = control.Source == "screen"
                ? access.AuthorizedScreenShareQuality
                : new ScreenShareQualityDto(1280, 720, 30, 1500);
            return ceiling is not null && width <= ceiling.Width && height <= ceiling.Height &&
                fps <= ceiling.FramesPerSecond && bitrate <= ceiling.BitrateKbps;
        }

        if (control.Type != "subscribe") return false;
        if (peer.IsBot && control.Enabled!.Value) return false;
        var current = await admissions.AuthorizeSignalingAsync(initialPermit.Identity, initialPermit.RoomName,
            cancellationToken).ConfigureAwait(false);
        peer.UpdateScreenPreviewAccess(current.Access);
        var subscribedSource = GetSource(control.Source);
        return !control.Enabled!.Value || (current.Access.ReceiveSources & subscribedSource) == subscribedSource;
    }

    private (long Publisher, long View) GetSubscribedEpochs(SfuPeer subscriber, MediaControl control)
    {
        if (control.Slot is not { } slot || string.IsNullOrWhiteSpace(control.Identity)) return (-1, -1);
        var publisher = room.FindBySlot(subscriber, slot);
        // Routing is scoped to the connection. A viewer's demand belongs to one screen publication.
        return publisher is not null && publisher.Identity == control.Identity && slot != subscriber.Slot
            ? (publisher.Epoch, publisher.ViewEpoch(GetSource(control.Source)))
            : (-1, -1);
    }

    private async Task SetUpstreamSourcesAsync(WebSocket upstream, ChannelReader<byte[]>? responses, SfuPeer peer,
        MediaPublishSources sources, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(UpstreamControlTimeout);
        foreach (var (source, flag) in SupportedSources)
        {
            if (source == "camera" && options.SourceCount < 4) continue;
            var enabled = sources.HasFlag(flag);
            var metadata = source == "screen" ? peer.GetVideoMetadata(flag) : null;
            var command = new ControlCommand("publish", source, enabled,
                Codec: source == "screen" && enabled ? metadata?.Codec ?? "av1" : null);
            await upstream.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command, JsonOptions),
                WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
            var response = responses is null
                ? await ReceiveMessageAsync(upstream, MaximumControlBytes, deadline.Token).ConfigureAwait(false)
                : await ReadUpstreamResponseAsync(responses, MaximumControlBytes, deadline.Token).ConfigureAwait(false);
            if (response is null || !IsSuccess(response))
                throw new WebSocketException($"The SFU rejected the initial publication for slot {peer.Slot}.");
        }
    }

    private static async Task<T> RunWithUpstreamFailureCloseAsync<T>(SfuPeer peer, Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch
        {
            peer.CloseConnection();
            throw;
        }
    }

    private static async Task RunWithUpstreamFailureCloseAsync(SfuPeer peer, Func<Task> operation)
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch
        {
            peer.CloseConnection();
            throw;
        }
    }

    private static async Task ReceiveUpstreamMessagesAsync(WebSocket upstream, ChannelWriter<byte[]> responses,
        TurnRenewals renewals, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                var response = await ReceiveMessageAsync(upstream, MaximumOfferBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (response is null) break;
                // Renewal is the only command with a correlation ID. A late response
                // must never occupy the reply slot of an ICE restart or publication.
                if (renewals.ConsumeReply(response)) continue;
                if (!responses.TryWrite(response))
                    throw new InvalidDataException("The SFU sent an unexpected signaling response.");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            responses.TryComplete(failure);
        }
    }

    private static async Task<byte[]> ReadUpstreamResponseAsync(ChannelReader<byte[]> responses, int maximumBytes,
        CancellationToken cancellationToken)
    {
        byte[] response;
        try
        {
            response = await responses.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException exception)
        {
            throw new WebSocketException("The SFU closed the signaling connection.", exception);
        }

        return response.Length > maximumBytes
            ? throw new InvalidDataException("SFU signaling message too large.")
            : response;
    }

    private async Task NotifyPublishedChangedAsync(SfuPeer peer, CancellationToken cancellationToken)
    {
        try
        {
            await BroadcastRosterAsync(peer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task BroadcastRosterAsync(SfuPeer scope,
        CancellationToken cancellationToken, bool sendRoster = true, bool sendVideoDemand = true)
    {
        await scope.RosterGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peers = room.GetPeers(scope);
            var payload = sendRoster ? SerializeRoster(peers) : null;
            foreach (var peer in peers)
            {
                if (peer is { Connected: true, IsBot: false })
                    peer.QueueRoster(payload, sendVideoDemand,
                        (latest, demand) => SendRosterAndDemandAsync(peer, peers, latest, demand));
            }
        }
        finally
        {
            scope.RosterGate.Release();
        }
    }

    internal static byte[] SerializeRoster(SfuPeer[] peers)
    {
        var roster = new Roster("roster", (RosterTrack[])[.. peers.SelectMany(peer =>
        {
            var (published, microphoneMuted, screenEpoch) = peer.PublicationState;
            return SupportedSources.Where(source => (published & source.Flag) != 0).Select(source =>
            {
                var metadata = peer.GetVideoMetadata(source.Flag);
                var epoch = source.Flag == MediaPublishSources.Screen ? screenEpoch : peer.Epoch;
                return new RosterTrack(peer.Slot, peer.Identity, source.Name, epoch,
                    metadata?.Width, metadata?.Height, metadata?.FramesPerSecond,
                    metadata?.TargetBitrateKbps, source.Name == "screen" ? metadata?.Codec : null,
                    source.Flag == MediaPublishSources.Microphone ? microphoneMuted : null,
                    source.Flag == MediaPublishSources.Screen && peer.HasScreenPreview(epoch) ? true : null);
            });
        })]);
        return JsonSerializer.SerializeToUtf8Bytes(roster, JsonOptions);
    }

    private static async Task SendRosterAndDemandAsync(SfuPeer peer, SfuPeer[] peers, byte[]? payload,
        bool sendVideoDemand)
    {
        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (payload is not null)
                await peer.SendAsync(payload, sendTimeout.Token).ConfigureAwait(false);
            if (!sendVideoDemand) return;
            foreach (var (name, flag) in SupportedSources.Where(source => IsVideoSource(source.Name)))
            {
                var viewed = peers.Any(viewer => viewer != peer && viewer.Views(peer, flag));
                if (!peer.RecordVideoDemand(flag, viewed)) continue;
                var notice = new ControlResponse("video-demand", Source: name, Enabled: viewed);
                await peer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(notice, JsonOptions),
                    sendTimeout.Token).ConfigureAwait(false);
            }
        }
        catch (WebSocketException)
        {
            peer.CloseConnection();
        }
        catch (OperationCanceledException)
        {
            peer.CloseConnection();
        }
    }

}
