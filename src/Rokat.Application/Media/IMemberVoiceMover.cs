using Rokat.Application.Security;

namespace Rokat.Application.Media;

/// <summary>Moves one exact current admission after checking the actor and destination on the server.</summary>
public interface IMemberVoiceMover
{
    Task MoveAsync(SessionPrincipal? actor, AdministrationPrincipal? owner, Guid userId,
        MoveMemberVoiceRequest request, CancellationToken cancellationToken = default);
}
