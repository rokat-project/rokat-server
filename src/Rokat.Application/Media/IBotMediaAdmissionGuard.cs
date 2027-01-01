namespace Rokat.Application.Media;

/// <summary>Rechecks machine leases independently of room inventory and confirms pending SFU removals.</summary>
public interface IBotMediaAdmissionGuard
{
    Task ReconcileBotAdmissionsAsync(CancellationToken cancellationToken = default);
    Task ConfirmBotRevocationAsync(Guid admissionId, CancellationToken cancellationToken = default);

    Task<MediaSessionAccess> GetBotAccessAsync(Bots.BotPrincipal actor, Guid admissionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetBotReceiveSourcesAsync(Guid userId, Guid authSessionId, Guid admissionId,
        CancellationToken cancellationToken = default);

    string GetBotRevocationState(Guid userId, Guid authSessionId, Guid admissionId);
}
