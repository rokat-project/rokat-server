using Rokat.Domain.Media;

namespace Rokat.Application.Media;

/// <summary>Isolates SFU administration and transport capacity from application permissions.</summary>
public interface IMediaRoomControl
{
    int? MaximumParticipantsPerRoom { get; }
    int RoomCapacity => MaximumParticipantsPerRoom ?? 16;
    Task<MediaRoomInventory> GetRoomInventoryAsync(CancellationToken cancellationToken = default);
    Task DeleteRoomAsync(string roomName, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaParticipantSnapshot>> GetParticipantsAsync(string roomName,
        CancellationToken cancellationToken = default);

    Task RemoveParticipantAsync(string roomName, string identity, CancellationToken cancellationToken = default);

    Task UpdateParticipantAsync(string roomName, string identity, MediaPublishSources sources,
        CancellationToken cancellationToken = default);

    Task UpdateBotParticipantAsync(string roomName, string identity, MediaPublishSources sources, bool canSubscribe,
        CancellationToken cancellationToken = default);
}
