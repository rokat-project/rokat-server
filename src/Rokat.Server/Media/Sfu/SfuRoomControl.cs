using Rokat.Application.Media;
using Rokat.Domain.Media;

namespace Rokat.Server.Media.Sfu;

/// <summary>Supplies in-process room presence and source revocation for the standalone SFU.</summary>
public sealed class SfuRoomControl(SfuRoomRegistry room,
    Rokat.Application.Operations.ServerRuntimeSettingsControl? runtime = null)
    : IMediaRoomControl
{
    public int? MaximumParticipantsPerRoom => runtime?.Current.MaximumVoiceParticipantsPerRoom ?? room.RoomCapacity;
    public int RoomCapacity => room.RoomCapacity;

    private static readonly MediaPublishSources[] SourceOrder =
    [
        MediaPublishSources.Microphone,
        MediaPublishSources.ScreenAudio,
        MediaPublishSources.Screen,
        MediaPublishSources.Camera
    ];
    public Task<MediaRoomInventory> GetRoomInventoryAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new MediaRoomInventory(room.GetRoomNames().ToHashSet(StringComparer.Ordinal), true));

    public Task DeleteRoomAsync(string roomName, CancellationToken cancellationToken = default)
    {
        foreach (var peer in room.GetPeers(roomName)) peer.CloseConnection();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MediaParticipantSnapshot>> GetParticipantsAsync(string roomName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<MediaParticipantSnapshot>>(ReadParticipants(roomName));
    }

    public Task RemoveParticipantAsync(string roomName, string identity,
        CancellationToken cancellationToken = default)
    {
        var peer = room.Find(roomName, identity);
        if (peer is null) return Task.CompletedTask;
        peer.CloseConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task UpdateParticipantAsync(string roomName, string identity, MediaPublishSources sources,
        CancellationToken cancellationToken = default)
    {
        var peer = room.Find(roomName, identity);
        return peer?.SetAllowedAsync(sources).WaitAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public Task UpdateBotParticipantAsync(string roomName, string identity, MediaPublishSources sources,
        bool canSubscribe, CancellationToken cancellationToken = default)
    {
        if (canSubscribe || (sources & ~MediaPublishSources.Microphone) != MediaPublishSources.None)
            throw new MediaAccessException("Forbidden");
        var peer = room.Find(roomName, identity);
        if (peer is null) return Task.CompletedTask;
        return !peer.IsBot
            ? throw new MediaAccessException("Forbidden")
            : peer.SetAllowedAsync(sources).WaitAsync(cancellationToken);
    }

    private MediaParticipantSnapshot[] ReadParticipants(string roomName)
    {
        return
        [
            .. room.GetPeers(roomName).Select(peer =>
            {
                var (published, microphoneMuted, _) = peer.PublicationState;
                var tracks = SourceOrder.Where(source => (published & source) != 0)
                    .Select(source => new MediaPublishedTrack($"sfu-{peer.Slot}-{source}", source,
                        Muted: source == MediaPublishSources.Microphone ? microphoneMuted : false)).ToArray();
                // A new connection can have the same admission identity as its predecessor.
                return new MediaParticipantSnapshot(peer.Identity, tracks, peer.ConnectionId);
            })
        ];
    }
}
