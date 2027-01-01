using Rokat.Application.Security;

namespace Rokat.Application.Moderation;

/// <summary>Returns public moderation failures without exposing rule internals or submitted content.</summary>
public sealed class AutoModException(
    string code,
    string? publicExplanation = null,
    DateTimeOffset? restrictedUntil = null,
    long? currentVersion = null) : Exception(code)
{
    public string Code { get; } = code;
    public string? PublicExplanation { get; } = publicExplanation;
    public DateTimeOffset? RestrictedUntil { get; } = restrictedUntil;
    public long? CurrentVersion { get; } = currentVersion;
}

public sealed record AutoModEventQuery(
    string? Cursor = null,
    int Limit = 30,
    Guid? UserId = null,
    Guid? RuleId = null,
    AutoModTrigger? Trigger = null,
    AutoModActionKind? Action = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null);

/// <summary>Coordinates current-session rule administration, private journal reads and member timeouts.</summary>
public interface IAutoModStore
{
    Task<AutoModSettingsDto> ReadSettingsAsync(CancellationToken ct = default);

    Task<AutoModSettingsDto> UpdateSettingsAsync(SessionPrincipal actor, UpdateAutoModSettingsRequest request,
        CancellationToken ct = default);

    Task<AutoModCatalogDto> GetCatalogAsync(Guid actorId, CancellationToken ct = default);
    Task<AutoModRulesResponse> GetRulesAsync(Guid actorId, CancellationToken ct = default);

    Task<AutoModRuleDto> WriteRuleAsync(SessionPrincipal actor, Guid? id, AutoModRuleWriteRequest request,
        CancellationToken ct = default);

    Task DeleteRuleAsync(SessionPrincipal actor, Guid id, AutoModRuleDeleteRequest request,
        CancellationToken ct = default);

    Task<AutoModTestResultDto> TestAsync(Guid actorId, AutoModTestRequest request, CancellationToken ct = default);
    Task<AutoModEventPageDto> GetEventsAsync(Guid actorId, AutoModEventQuery query, CancellationToken ct = default);
    Task<AutoModEventDto> GetEventAsync(Guid actorId, Guid id, CancellationToken ct = default);

    Task<AutoModEventDto> ReviewEventAsync(SessionPrincipal actor, Guid id, AutoModFalsePositiveRequest request,
        CancellationToken ct = default);

    Task<MemberTimeoutDto> GetTimeoutAsync(Guid actorId, Guid userId, CancellationToken ct = default);

    Task<MemberTimeoutDto> SetTimeoutAsync(SessionPrincipal actor, Guid userId, MemberTimeoutRequest request,
        CancellationToken ct = default);
}
