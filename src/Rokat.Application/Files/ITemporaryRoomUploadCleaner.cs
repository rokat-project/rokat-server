namespace Rokat.Application.Files;

/// <summary>Removes transport staging bytes after a temporary room has cancelled their upload intents.</summary>
public interface ITemporaryRoomUploadCleaner
{
    Task DeleteAsync(string tusId, CancellationToken cancellationToken = default);
}
