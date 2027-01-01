using Rokat.Application.Security;

namespace Rokat.Application.Bots;

/// <summary>Exposes addressed command operations without exposing transport or persistence to callers.</summary>
public interface IBotInteractionService
{
    Task<IReadOnlyList<BotCommandCatalogEntryDto>> GetCommandsAsync(SessionPrincipal actor, Guid channelId,
        CancellationToken ct = default);

    Task<BotInteractionDto> InvokeAsync(SessionPrincipal actor, BotInteractionRequest request,
        CancellationToken ct = default);

    Task<BotInteractionDto> GetForUserAsync(SessionPrincipal actor, Guid id, CancellationToken ct = default);
    Task<BotInteractionDto> GetForBotAsync(BotPrincipal actor, Guid id, CancellationToken ct = default);

    Task<BotInteractionDto> RespondAsync(BotPrincipal actor, Guid id, BotInteractionResponseRequest request,
        CancellationToken ct = default);

    Task<BotInteractionSnapshotDto> GetSnapshotAsync(BotPrincipal actor, CancellationToken ct = default);

    Task<BotInteractionReplayDto> GetEventsAsync(BotPrincipal actor, long after, int limit,
        CancellationToken ct = default);

    Task<BotInteractionDto> InvokeComponentAsync(SessionPrincipal actor, BotComponentInvokeRequest request,
        CancellationToken ct = default);

    Task<BotMessageDto> SendMessageAsync(BotPrincipal actor, Guid channelId, BotMessageSendRequest request,
        CancellationToken ct = default);

    Task<BotMessageDto> EditMessageAsync(BotPrincipal actor, Guid channelId, Guid messageId,
        BotMessageEditRequest request, CancellationToken ct = default);

    Task<BotMessageDto> DeleteMessageAsync(BotPrincipal actor, Guid channelId, Guid messageId,
        BotMessageDeleteRequest request, CancellationToken ct = default);

    Task<BotInteractionDto> UpdateProgressAsync(BotPrincipal actor, Guid id, BotInteractionProgressRequest request,
        CancellationToken ct = default);

    Task<BotInteractionDto> RequestCancellationAsync(SessionPrincipal actor, Guid id,
        BotInteractionCancelRequest request, CancellationToken ct = default);

    Task<BotInteractionDto> AcknowledgeCancellationAsync(BotPrincipal actor, Guid id,
        BotInteractionCancellationAckRequest request, CancellationToken ct = default);

    Task<BotInteractionDto> PresentAsync(BotPrincipal actor, Guid id, BotInteractionPresentationRequest request,
        CancellationToken ct = default);

    Task<BotInteractionDto> SubmitInputAsync(SessionPrincipal actor, Guid id, BotInteractionSubmitRequest request,
        CancellationToken ct = default);

    Task<BotSelectionPageDto> QuerySelectionsAsync(SessionPrincipal actor, BotSelectionQueryRequest request,
        CancellationToken ct = default);

    Task ExpirePendingAsync(CancellationToken ct = default);
    Task CancelInstallationAsync(Guid installationId, CancellationToken ct = default);
}

/// <summary>Supplies current short application leases without treating an external service as a local process.</summary>
public interface IBotOnlinePresence
{
    bool IsOnline(Guid installationId);
}
