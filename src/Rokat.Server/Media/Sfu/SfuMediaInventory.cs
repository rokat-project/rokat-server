using Rokat.Application.Diagnostics;
using Rokat.Application.Media;

namespace Rokat.Server.Media.Sfu;

/// <summary>Reports media inventory from observed Pion peers when the SFU gateway is enabled.</summary>
internal sealed class SfuMediaInventory(SfuRoomRegistry rooms, IMediaRoomControl control) : IMediaRoomInventory
{
    public string MetricSource => "rokat.sfu.room_registry";

    public Task<IReadOnlyList<MediaInventoryRoom>> GetRoomsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<MediaInventoryRoom>>((MediaInventoryRoom[])[.. rooms.GetObservedRooms()
            .Select(room => new MediaInventoryRoom(room.Name, room.Instance))]);
    }

    public Task<IReadOnlyList<MediaParticipantSnapshot>> GetParticipantsAsync(string roomName,
        CancellationToken cancellationToken = default) => control.GetParticipantsAsync(roomName, cancellationToken);
}
