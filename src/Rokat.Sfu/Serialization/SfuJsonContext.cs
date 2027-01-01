using System.Text.Json.Serialization;

using Rokat.Sfu.Contracts;

namespace Rokat.Sfu.Serialization;

/// <summary>Provides JSON metadata for the SFU's HTTP and WebSocket payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(OfferRequest))]
[JsonSerializable(typeof(OfferResponse))]
[JsonSerializable(typeof(IceRestartRequest))]
[JsonSerializable(typeof(IceRestartResponse))]
[JsonSerializable(typeof(TurnRenewRequest))]
[JsonSerializable(typeof(TurnRenewResponse))]
[JsonSerializable(typeof(IceCandidateSignal))]
[JsonSerializable(typeof(MediaControlCommand))]
[JsonSerializable(typeof(MediaControlResponse))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(RoomSnapshot))]
[JsonSerializable(typeof(PeerSnapshot[]))]
internal partial class SfuJsonContext : JsonSerializerContext;
