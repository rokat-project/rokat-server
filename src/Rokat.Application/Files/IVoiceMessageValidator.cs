namespace Rokat.Application.Files;

/// <summary>Validates the stored audio behind a voice upload before it can become a channel message.</summary>
public interface IVoiceMessageValidator
{
    Task<int> ValidateAsync(Guid uploadId, Guid userId, Guid channelId, int claimedDurationMilliseconds,
        CancellationToken cancellationToken);
}
