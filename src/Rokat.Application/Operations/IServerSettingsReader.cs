namespace Rokat.Application.Operations;

/// <summary>Reads the public server description from persistent settings.</summary>
public interface IServerSettingsReader
{
    Task<ServerDescription> ReadAsync(CancellationToken cancellationToken);
}
