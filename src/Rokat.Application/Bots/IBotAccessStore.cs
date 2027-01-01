using Rokat.Application.Security;

namespace Rokat.Application.Bots;

/// <summary>Identifies an authenticated bot installation and its current authorization generation.</summary>
public sealed record BotPrincipal(Guid UserId, Guid InstallationId, Guid SessionId, long AuthorizationGeneration)
{
    /// <summary>Preserves the installation and grant version when a bot uses a shared session operation.</summary>
    public SessionPrincipal ToSessionPrincipal()
    {
        return new SessionPrincipal(UserId, SessionId, 0, InstallationId, AuthorizationGeneration);
    }

    /// <summary>Creates the bot identity represented by an authenticated bot session.</summary>
    public static BotPrincipal FromSession(SessionPrincipal principal)
    {
        return new BotPrincipal(principal.UserId, principal.BotInstallationId!.Value, principal.SessionId,
            principal.AuthorizationGeneration);
    }
}

public sealed record BotAccessContext(
    Guid InstallationId,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<Guid> Channels);

/// <summary>Revalidates machine sessions and the current per-installation consent boundary.</summary>
public interface IBotAccessStore
{
    Task RecordActivityAsync(BotPrincipal principal, CancellationToken cancellationToken = default);
    Task<BotPrincipal> AuthenticateAsync(string bearer, CancellationToken cancellationToken = default);
    Task<BotAccessContext> RequireCurrentAsync(BotPrincipal principal, CancellationToken cancellationToken = default);
    Task<BotAccessContext> RequireRuntimeAsync(BotPrincipal principal, CancellationToken cancellationToken = default);
}

/// <summary>Coordinates durable administrator consent and external-operator credentials.</summary>
public interface IBotInstallationService
{
    Task<BotInstallationIntentDto> CreateAsync(Guid administrationSessionId, CreateBotInstallationRequest request,
        CancellationToken ct);

    Task<BotInstallationIntentDto> GetIntentAsync(Guid administrationSessionId, Guid id, CancellationToken ct);

    Task<BotInstallationIntentDto> ApproveAsync(Guid administrationSessionId, Guid id,
        ApproveBotInstallationRequest request, CancellationToken ct);

    Task<BotInstallationIntentDto> CancelAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, CancellationToken ct);

    Task<IReadOnlyList<BotInstallationDto>> ListAsync(Guid administrationSessionId, CancellationToken ct);
    Task<BotInstallationDto> GetAsync(Guid administrationSessionId, Guid id, CancellationToken ct);

    Task<BotInstallationDto> UpdateAsync(Guid administrationSessionId, Guid id, UpdateBotInstallationRequest request,
        CancellationToken ct);

    Task<BotInstallationDto> RenameAsync(Guid administrationSessionId, Guid id, UpdateBotLocalProfileRequest request,
        CancellationToken ct);

    Task<BotInstallationDto> SetEnabledAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, bool enabled, CancellationToken ct);

    Task<BotInstallationDto> DeleteAsync(Guid administrationSessionId, Guid id, BotInstallationMutationRequest request,
        CancellationToken ct);

    Task<BotInstallationDto> RefreshManifestAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, CancellationToken ct);

    Task<BotInstallationExchangeResponse> ExchangeAsync(Guid id, BotInstallationExchangeRequest request,
        CancellationToken ct);

    Task<BotTokenResponse> TokenAsync(BotTokenRequest request, CancellationToken ct);
    Task<BotCredentialRotationResponse> RotateAsync(BotCredentialRotationRequest request, CancellationToken ct);
    Task<BotMeDto> GetSelfAsync(BotPrincipal principal, CancellationToken ct);

    Task<BotMeDto> EditOwnProfileAsync(BotPrincipal principal, BotOwnProfileUpdateRequest request,
        CancellationToken ct);

    Task ProposeManifestAsync(BotPrincipal principal, BotManifestProposalRequest request, CancellationToken ct);
    Task<bool> DispatchNextHandshakeAsync(CancellationToken ct);
}
