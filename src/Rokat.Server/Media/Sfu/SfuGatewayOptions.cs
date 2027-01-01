namespace Rokat.Server.Media.Sfu;

/// <summary>Configures the opt-in local gateway to the bounded SFU.</summary>
public sealed record SfuGatewayOptions(Uri SfuUrl, string SfuBearerToken, int MaximumRooms = 128,
    int MaximumPeers = 512, int RoomCapacity = SfuGatewayOptions.DefaultRoomCapacity, int SourceCount = 3)
{
    private const int DefaultRoomCapacity = 16;

    public bool Enabled => SfuBearerToken.Length >= 32;

    public static SfuGatewayOptions FromEnvironment() => FromSettings(Environment.GetEnvironmentVariable);

    internal static SfuGatewayOptions FromSettings(Func<string, string?> read)
    {
        var rawUrl = read("ROKAT_SFU_URL");
        var token = read("ROKAT_SFU_TOKEN");
        var maxRooms = ReadBoundedInteger(read, "ROKAT_SFU_MAX_ROOMS", 128, 1, 4096);
        var maximumPeers = ReadBoundedInteger(read, "ROKAT_SFU_MAX_PEERS", 512, 1, 4096);
        var roomCapacity = ReadBoundedInteger(read, "ROKAT_SFU_ROOM_CAPACITY", DefaultRoomCapacity, 2, 32);
        var profile = read("ROKAT_SFU_PROFILE");
        var sourceCount = ReadBoundedInteger(read, "ROKAT_SFU_SOURCE_COUNT",
            string.Equals(profile, "media", StringComparison.OrdinalIgnoreCase) ? 4 : 3, 3, 4);

        if (string.IsNullOrWhiteSpace(rawUrl) && string.IsNullOrWhiteSpace(token))
        {
            return new SfuGatewayOptions(new Uri("ws://127.0.0.1:5091/rtc"), string.Empty,
                maxRooms, maximumPeers, roomCapacity, sourceCount);
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url) || url.Scheme is not ("ws" or "wss") ||
            !url.IsLoopback || url.AbsolutePath != "/rtc" || !string.IsNullOrEmpty(url.Query) ||
            !string.IsNullOrEmpty(url.UserInfo) || token is null || token.Length < 32)
            throw new InvalidOperationException(
                "SFU requires a loopback /rtc WebSocket URL and a bearer token of at least 32 characters.");

        return new SfuGatewayOptions(url, token, maxRooms, maximumPeers, roomCapacity, sourceCount);
    }

    private static int ReadBoundedInteger(Func<string, string?> read, string setting, int fallback, int minimum, int maximum)
    {
        var raw = read(setting);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!int.TryParse(raw, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{setting} must be an integer from {minimum} to {maximum}.");
        return parsed;
    }
}
