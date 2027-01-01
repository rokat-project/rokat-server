using Rokat.Application.Media;

namespace Rokat.Application.Diagnostics;

public sealed record MediaInventoryRoom(string Name, string Sid);

/// <summary>Reads the configured SFU inventory without inferring activity from Rokat admissions.</summary>
public interface IMediaRoomInventory
{
    string MetricSource { get; }

    Task<IReadOnlyList<MediaInventoryRoom>> GetRoomsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaParticipantSnapshot>> GetParticipantsAsync(string roomName,
        CancellationToken cancellationToken = default);
}
