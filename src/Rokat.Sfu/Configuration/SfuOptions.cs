using System.Net;

namespace Rokat.Sfu.Configuration;

/// <summary>Contains the fixed room and network settings for the standalone SFU.</summary>
internal sealed record SfuOptions(int RoomSize, int UdpPort, string? Token, int SlowSlot, int SlowDelayMs,
    string Profile, int MaximumRooms, int GatewaySourceCount)
{
    private const int MaximumRoomSize = 32;
    public int SourceCount => Profile switch
    {
        "screen-audio" => 2,
        "screen" => 3,
        "media" => 4,
        _ => 1
    };

    public static SfuOptions FromEnvironment()
    {
        var roomSize = ReadInteger("ROKAT_SFU_ROOM_CAPACITY", 16, 2, MaximumRoomSize);
        var udpPort = ReadInteger("ROKAT_SFU_UDP_PORT", 7882, 1, 65535);
        if (ApplicationAddressPolicy.LanDebugConfigured && !ApplicationAddressPolicy.LanDebugEnabled)
            throw new InvalidOperationException("ROKAT_LAN_DEBUG_CIDR must specify a canonical private IPv4 network.");

        var advertisedIps = Environment.GetEnvironmentVariable("ROKAT_SFU_ADVERTISED_IPS");
        if (!string.IsNullOrWhiteSpace(advertisedIps) && advertisedIps.Split(',').Any(value =>
                !IPAddress.TryParse(value.Trim(), out var parsedAdvertisedIp) ||
                parsedAdvertisedIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                !ApplicationAddressPolicy.IsSupportedAddress(parsedAdvertisedIp)))
        {
            throw new InvalidOperationException("ROKAT_SFU_ADVERTISED_IPS must contain IPv4 addresses permitted by the application endpoint policy, separated by commas.");
        }
        var slowSlot = ReadInteger("ROKAT_SFU_SLOW_SLOT", -1, -1, roomSize - 1);
        var slowDelayMs = ReadInteger("ROKAT_SFU_SLOW_DELAY_MS", 0, 0, 5000);
        var token = Environment.GetEnvironmentVariable("ROKAT_SFU_TOKEN");
        var profile = Environment.GetEnvironmentVariable("ROKAT_SFU_PROFILE");
        if (string.IsNullOrWhiteSpace(profile)) profile = "voice";
        if (!string.Equals(profile, "voice", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(profile, "screen-audio", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(profile, "screen", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(profile, "media", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ROKAT_SFU_PROFILE must be 'voice', 'screen-audio', 'screen' or 'media'.");
        profile = profile.ToLowerInvariant();

        var maximumRooms = ReadInteger("ROKAT_SFU_MAX_ROOMS", 128, 1, 4096);
        var gatewaySourceCount = ReadInteger("ROKAT_SFU_SOURCE_COUNT", profile == "media" ? 4 : 3, 3, 4);

        if (slowSlot < 0) slowDelayMs = 0;

        return new SfuOptions(roomSize, udpPort, token, slowSlot, slowDelayMs, profile, maximumRooms,
            gatewaySourceCount);
    }

    private static int ReadInteger(string name, int fallback, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
        {
            throw new InvalidOperationException($"{name} must be an integer from {minimum} to {maximum}.");
        }

        return parsed;
    }
}
