using Rokat.Contracts;

namespace Rokat.Application.Bots;

/// <summary>Supplies current bounded public presence, typing and media metadata independently of the durable resource journal.</summary>
public interface IBotResourceEphemeralSource
{
    long Epoch { get; }

    Task<IReadOnlyList<BotResourceEventDto>> ReadAsync(BotPrincipal actor, Guid scopeId,
        IReadOnlySet<string> categories, CancellationToken cancellationToken);
}
