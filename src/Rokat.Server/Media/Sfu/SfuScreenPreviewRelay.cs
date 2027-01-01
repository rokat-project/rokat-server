using System.Text.Json;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts.Media;
using Rokat.Domain.Media;

namespace Rokat.Server.Media.Sfu;

/// <summary>Relays optional screen previews to authorized participants without affecting video subscriptions.</summary>
internal sealed class SfuScreenPreviewRelay(SfuRoomRegistry room, IMediaSignalingAdmissionStore admissions)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaximumPreviewImageBytes = ScreenPreviewImage.MaximumBytes;

    internal async Task HandleAsync(byte[] message, string type, SfuPeer peer,
        CancellationToken cancellationToken)
    {
        if (!peer.CanReceiveScreenPreview || message.Length > ScreenPreviewFragments.FrameLimit) return;
        try
        {
            if (type == "screen-preview-request")
            {
                if (message.Length > ScreenPreviewFragments.ControlLimit || !peer.CanRequestScreenPreview) return;
                var request = JsonSerializer.Deserialize<PreviewRequest>(message, JsonOptions);
                if (request is not { Epoch: > 0, Identity.Length: > 0 and <= 128 }) return;
                var publisher = room.FindBySlot(peer, request.Slot);
                if (publisher is null || publisher == peer || publisher.Identity != request.Identity ||
                    !publisher.HasScreenPreview(request.Epoch)) return;
                var (frame, demandId) = publisher.RequestScreenPreview(peer, request.Epoch);
                if (frame is not null)
                    await DeliverAsync(peer, publisher, request.Epoch, frame, cancellationToken).ConfigureAwait(false);
                else if (demandId is { } id)
                {
                    var demand = JsonSerializer.SerializeToUtf8Bytes(
                        new PreviewDemand("screen-preview-demand", request.Epoch, id), JsonOptions);
                    publisher.QueueScreenPreview(demand, true, publisher.Slot,
                        () => publisher.IsScreenPreviewDemandCurrent(request.Epoch, id));
                }
                return;
            }

            var response = JsonSerializer.Deserialize<PreviewFrame>(message, JsonOptions);
            if (response is not { Epoch: > 0, ScreenPreviewId: var previewId, Image: { } image } ||
                previewId == Guid.Empty || !peer.IsScreenPreviewDemandCurrent(response.Epoch, previewId) ||
                TryReadPreviewImage(image) is not { } imageBytes) return;
            var publisherAccess = await admissions.AuthorizeSignalingAsync(peer.Identity, peer.RoomName, cancellationToken)
                .ConfigureAwait(false);
            if (publisherAccess.Access.ChannelId != peer.ChannelId || publisherAccess.Access.Identity != peer.Identity ||
                (publisherAccess.Access.Sources & MediaPublishSources.Screen) == 0 ||
                publisherAccess.Revoked.IsCancellationRequested) return;
            var frameBytes = JsonSerializer.SerializeToUtf8Bytes(
                new PreviewDelivery("screen-preview-frame", peer.Slot, response.Epoch, imageBytes), JsonOptions);
            if (frameBytes.Length > ScreenPreviewFragments.FrameLimit) return;
            var viewers = peer.CompleteScreenPreview(response.Epoch, previewId, frameBytes, publisherAccess.Revoked);
            foreach (var viewer in viewers)
                await DeliverAsync(viewer, peer, response.Epoch, frameBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException) { }
        catch (Exception error) when (IsAccessDenied(error)) { }
    }

    private static bool IsAccessDenied(Exception error) => error is MediaAccessException or
        UnauthorizedAccessException or SessionRevokedException or SessionExpiredException or TextChannelException;

    private async Task DeliverAsync(SfuPeer viewer, SfuPeer publisher, long epoch, byte[] frame,
        CancellationToken cancellationToken)
    {
        if (!viewer.CanRequestScreenPreview || !publisher.IsScreenPreviewDeliveryCurrent(epoch, frame)) return;
        MediaSignalingAccess access;
        try
        {
            access = await admissions.AuthorizeSignalingAsync(viewer.Identity, viewer.RoomName, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (IsAccessDenied(error)) { return; }

        viewer.UpdateScreenPreviewAccess(access.Access);
        if (access.Access.ChannelId != publisher.ChannelId || access.Access.Identity != viewer.Identity ||
            !access.Access.CanSubscribe || (access.Access.ReceiveSources & MediaPublishSources.Screen) == 0 ||
            !viewer.CanRequestScreenPreview || access.Revoked.IsCancellationRequested ||
            !publisher.IsScreenPreviewDeliveryCurrent(epoch, frame)) return;
        viewer.QueueScreenPreview(frame, false, publisher.Slot, () => viewer.CanRequestScreenPreview &&
            !access.Revoked.IsCancellationRequested && publisher.IsScreenPreviewDeliveryCurrent(epoch, frame));
    }

    /// <summary>Checks the bounded JPEG envelope and dimensions before retaining a preview.</summary>
    internal static bool IsValidPreviewImage(string image) => TryReadPreviewImage(image) is not null;

    private static byte[]? TryReadPreviewImage(string image)
    {
        if (image.Length is < 8 or > ((MaximumPreviewImageBytes + 2) / 3 * 4) ||
            image.Length % 4 != 0 || image.Any(char.IsWhiteSpace)) return null;
        var bytes = new byte[MaximumPreviewImageBytes];
        return Convert.TryFromBase64String(image, bytes, out var count) &&
               ScreenPreviewImage.IsValid(bytes.AsSpan(0, count)) ? bytes[..count] : null;
    }

    private sealed record PreviewRequest(string Type, int Slot, long Epoch, string? Identity);
    private sealed record PreviewFrame(string Type, long Epoch, Guid ScreenPreviewId, string? Image);
    private sealed record PreviewDemand(string Type, long Epoch, Guid ScreenPreviewId);
    private sealed record PreviewDelivery(string Type, int Slot, long Epoch, byte[] Image);
}
