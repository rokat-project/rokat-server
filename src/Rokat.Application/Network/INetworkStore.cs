using Rokat.Application.Security;

namespace Rokat.Application.Network;

/// <summary>Persists the server's Network policy and its users' protected copies and discovery contributions.</summary>
public interface INetworkStore
{
    Task<NetworkSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task<NetworkSettingsDto> GetOwnerSettingsAsync(CancellationToken cancellationToken = default);
    Task<NetworkSettingsDto> UpdateSettingsAsync(SessionPrincipal principal, UpdateNetworkSettingsRequest request,
        CancellationToken cancellationToken = default);

    Task<NetworkProfileDto?> GetProfileAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<NetworkProfileStateDto> GetProfileStateAsync(Guid userId, Guid deviceId,
        CancellationToken cancellationToken = default);
    Task<NetworkProfileDto> RecoverAsync(NetworkRecoverRequest request,
        CancellationToken cancellationToken = default);
    Task<NetworkProfileStateDto> WriteProfileAsync(SessionPrincipal principal, Guid deviceId,
        NetworkWriteProfileRequest request, CancellationToken cancellationToken = default);
    Task<NetworkProfileStateDto> DeleteProfileAsync(SessionPrincipal principal, NetworkDeleteProfileRequest request,
        CancellationToken cancellationToken = default);

    Task<NetworkContributionStateDto> GetContributionStateAsync(Guid userId,
        CancellationToken cancellationToken = default);
    Task<NetworkContributionStateDto> WriteContributionAsync(SessionPrincipal principal, NetworkContributionRequest request,
        CancellationToken cancellationToken = default);
    Task<NetworkPageDto> GetContributionPageAsync(Guid userId, string? cursor,
        CancellationToken cancellationToken = default);

    Task<int> PurgeExpiredProfilesAsync(DateTimeOffset now, int batchSize,
        CancellationToken cancellationToken = default);
}
