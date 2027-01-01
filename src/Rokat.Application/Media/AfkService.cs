using Rokat.Application.Security;

namespace Rokat.Application.Media;

/// <summary>Separates client-reported inactivity and silent room membership from SFU admission.</summary>
public interface IAfkStore
{
    Task<AfkSettingsDto> ReadSettingsAsync(CancellationToken ct = default);

    Task<AfkSettingsDto> UpdateSettingsAsync(Guid adminSessionId, UpdateAfkSettingsRequest request,
        CancellationToken ct = default);

    Task<AfkStateResponse> GetStateAsync(SessionPrincipal principal, CancellationToken ct = default);

    Task<AfkStateResponse> ReportAsync(SessionPrincipal principal, ReportActivityRequest request,
        CancellationToken ct = default);

    Task<AfkStateResponse> EnterAfkAsync(SessionPrincipal principal, Guid channelId,
        Guid? expectedExistingSessionId, CancellationToken ct = default);
}

/// <summary>Authenticates user activity and separately authenticates administrator configuration.</summary>
public sealed class AfkService(SessionService sessions, AdministrationService administration, IAfkStore store)
{
    public async Task<AfkStateResponse> GetStateAsync(string token, CancellationToken ct)
    {
        return await store.GetStateAsync(await sessions.AuthenticateAccessAsync(token, cancellationToken: ct), ct);
    }

    public async Task<AfkStateResponse> EnterAsync(string token, Guid channelId,
        Guid? expectedExistingSessionId, CancellationToken ct)
    {
        return await store.EnterAfkAsync(await sessions.AuthenticateAccessAsync(token, cancellationToken: ct),
            channelId, expectedExistingSessionId, ct);
    }

    public async Task<AfkSettingsDto> ReadAdministratorAsync(string token, CancellationToken ct)
    {
        await administration.AuthenticateSectionAsync(token, "media", cancellationToken: ct);
        return await store.ReadSettingsAsync(ct);
    }

    public async Task<AfkSettingsDto>
        UpdateAsync(string token, UpdateAfkSettingsRequest request, CancellationToken ct)
    {
        return await store.UpdateSettingsAsync(
            (await administration.AuthenticateSectionAsync(token, "media", cancellationToken: ct)).SessionId, request,
            ct);
    }
}
