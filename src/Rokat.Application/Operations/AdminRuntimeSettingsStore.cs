using Rokat.Application.Security;

namespace Rokat.Application.Operations;

public sealed record RuntimeSettingsValues(long Version, int MaximumVoiceParticipantsPerRoom,
    int MaximumActiveVoiceRooms, int MaximumActiveVoicePeers, int MaximumActiveForumTopics,
    string DefaultBotTimeZone);

public sealed record UpdateRuntimeSettingsCommand(Guid RequestId, long ExpectedVersion,
    int MaximumVoiceParticipantsPerRoom, int MaximumActiveVoiceRooms, int MaximumActiveVoicePeers,
    int MaximumActiveForumTopics, string DefaultBotTimeZone);

/// <summary>Persists an authorized server-wide policy using optimistic concurrency.</summary>
public interface IAdminRuntimeSettingsStore
{
    Task<RuntimeSettingsValues> GetAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task<RuntimeSettingsValues> UpdateAsync(Guid sessionId, UpdateRuntimeSettingsCommand request,
        CancellationToken cancellationToken = default);
}
