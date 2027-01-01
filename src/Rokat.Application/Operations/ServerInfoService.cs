namespace Rokat.Application.Operations;

/// <summary>Provides the current public server identity and published appearance.</summary>
public sealed class ServerInfoService(IServerSettingsReader settingsReader,
    ServerRuntimeSettingsControl? runtimeSettings = null, bool incomingWebhooksEnabled = false)
{
    public async Task<ServerDescription> GetAsync(CancellationToken cancellationToken)
    {
        var server = await settingsReader.ReadAsync(cancellationToken);
        if (runtimeSettings is null) return server;
        var current = runtimeSettings.Current;
        return server with
        {
            IncomingWebhooksEnabled = incomingWebhooksEnabled,
            VoiceRoomCapacity = current.VoiceRoomCapacity,
            MaximumVoiceParticipantsPerRoom = current.MaximumVoiceParticipantsPerRoom
        };
    }
}
