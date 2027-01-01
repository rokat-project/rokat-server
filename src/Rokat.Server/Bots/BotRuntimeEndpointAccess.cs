namespace Rokat.Server.Bots;

/// <summary>Explicitly admits machine sessions to an endpoint whose service enforces the current bot grant.</summary>
public sealed class BotRuntimeEndpointAccess
{
    public static BotRuntimeEndpointAccess Instance { get; } = new();

    private BotRuntimeEndpointAccess()
    {
    }
}
