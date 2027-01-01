using Rokat.Application.Security;

namespace Rokat.Application.Media;

/// <summary>Persists global media ceilings and revokes only screen authorizations which exceed the new ceiling.</summary>
public interface IServerMediaQualityStore
{
    Task<ServerMediaQualityDto> ReadAsync(CancellationToken cancellationToken = default);

    Task<ServerMediaQualityDto> UpdateAsync(Guid adminSessionId, UpdateServerMediaQualityRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Authenticates ordinary policy readers separately from administrators allowed to change global limits.</summary>
public sealed class ServerMediaQualityService(
    SessionService sessions,
    AdministrationService administration,
    IServerMediaQualityStore store)
{
    public async Task<ServerMediaQualityDto> ReadAsync(string token, CancellationToken ct = default)
    {
        await sessions.AuthenticateAccessAsync(token, cancellationToken: ct);
        return await store.ReadAsync(ct);
    }

    public async Task<ServerMediaQualityDto> ReadAdministratorAsync(string token, CancellationToken ct = default)
    {
        await administration.AuthenticateSectionAsync(token, "media", cancellationToken: ct);
        return await store.ReadAsync(ct);
    }

    public async Task<ServerMediaQualityDto> UpdateAsync(string token, UpdateServerMediaQualityRequest request,
        CancellationToken ct = default)
    {
        var admin = await administration.AuthenticateSectionAsync(token, "media", cancellationToken: ct);
        return await store.UpdateAsync(admin.SessionId, request, ct);
    }
}

/// <summary>Checks current room and source rights before issuing or withdrawing one explicit screen publication authorization.</summary>
public interface IScreenShareAuthorizationStore
{
    Task<MediaSessionAccess> AuthorizeScreenShareAsync(SessionPrincipal principal, Guid sessionId,
        ScreenShareQualityDto quality,
        CancellationToken cancellationToken = default);

    Task<MediaSessionAccess> StopScreenShareAsync(SessionPrincipal principal, Guid sessionId,
        CancellationToken cancellationToken = default);
}
