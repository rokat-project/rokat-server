using System.Text.Json;

namespace Rokat.Sfu.Contracts;

internal sealed record RoomSnapshot(bool NativeStarted, int RoomSize, int LogicalRoomCount, int ConnectedPeers, int ReservedPeers,
    int ActiveNativePeers, long IngressPackets, long RtcpPackets, long ScreenPliEvents, long KeyframeRequests,
    long KeyframeRequestsAccepted, long KeyframeRequestsDeferred, long KeyframeRequestErrors,
    long OutboundPackets, long OutboundDrops,
    long OutboundWriteErrors,
    long SlowSubscriberDrops, long StaleSlotPackets, long NativeIngressDrops, int? SlowSlot, int SlowDelayMs,
    string Profile,
    PeerSnapshot[] Subscribers);

internal sealed record PeerSnapshot(int Slot, long Handle, long Generation, long OutboundPackets, long OutboundDrops,
    long OutboundWriteErrors, int QueuedPackets, long[] CameraLayerPackets);

internal sealed record OfferRequest(int Slot, string Offer, long Epoch = 0, string? RoomKey = null, bool Trickle = false,
    Guid? TurnAccountId = null);
internal sealed record OfferResponse(string Answer);
internal sealed record TurnRenewRequest(string Type, long RequestId, string? Relay);
internal sealed record TurnRenewResponse(string Type, long RequestId, string Status);
internal sealed record IceRestartRequest(string Type, string? Offer);
internal sealed record IceRestartResponse(string Type, string? Answer);
internal sealed record IceCandidateSignal(string Type, JsonElement Candidate);

/// <summary>Represents a post-answer request to change one media publication or subscription.</summary>
internal sealed record MediaControlCommand(string? Type, int? Slot, string? Source, bool? Enabled, long? Epoch,
    int? SpatialLayer, int? TargetBitrateKbps, string? Codec);

/// <summary>Returns the accepted media control request or its validation error.</summary>
internal sealed record MediaControlResponse(string Type,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Slot = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Source = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? Enabled = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Error = null);

internal sealed record StatusResponse(string Status);
