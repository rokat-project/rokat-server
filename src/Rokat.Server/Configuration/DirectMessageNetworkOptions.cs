using System.Globalization;

namespace Rokat.Server.Configuration;

/// <summary>Configures STUN and TURN endpoints advertised for direct-message peer connections.</summary>
public sealed class DirectMessageNetworkOptions
{
    public const string SectionName = "DirectMessages";

    public int StunPort { get; set; }
    public string? StunHost { get; set; }
    public string? TurnHost { get; set; }
    public int TurnUdpPort { get; set; }
    public string? TurnRelayPortRange { get; set; } = "30000-30049";

    public async Task ValidateAsync(string publicServerUrl,
        CancellationToken cancellationToken = default)
    {
        if (StunPort is < 0 or > 65535)
            throw new InvalidOperationException("DirectMessages:StunPort must be between 0 and 65535.");
        if (TurnUdpPort is < 0 or > 65535)
            throw new InvalidOperationException("DirectMessages:TurnUdpPort must be between 0 and 65535.");
        var turnEnabled = TurnUdpPort > 0;
        if (turnEnabled) _ = ParseTurnRelayPortRange();

        if (StunPort == 0 && !turnEnabled) return;
        if (string.IsNullOrWhiteSpace(publicServerUrl) || !Uri.TryCreate(publicServerUrl, UriKind.Absolute,
                out var publicOrigin))
            throw new InvalidOperationException("Rokat:PublicServerUrl is invalid for direct-message network endpoints.");

        if (StunPort > 0)
            await ValidateAdvertisedEndpointAsync(StunHost, publicOrigin.Host, StunPort, "stun",
                "DirectMessages:StunHost", cancellationToken);
        if (turnEnabled)
            await ValidateAdvertisedEndpointAsync(TurnHost, publicOrigin.Host, TurnUdpPort, "turn",
                "DirectMessages:TurnHost", cancellationToken);
    }

    public (int MinimumPort, int MaximumPort) ParseTurnRelayPortRange()
    {
        var range = TurnRelayPortRange.AsSpan();
        var separator = range.IndexOf('-');
        if (separator <= 0 ||
            !int.TryParse(range[..separator], NumberStyles.None,
                CultureInfo.InvariantCulture, out var minimum) ||
            !int.TryParse(range[(separator + 1)..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var maximum) ||
            range[0] == '0' || range[separator + 1] == '0' ||
            minimum < 1024 || minimum > maximum || maximum > 65534 || maximum - minimum + 1 > 1024)
            throw new InvalidOperationException(
                "DirectMessages:TurnRelayPortRange must use FIRST-LAST with up to 1024 ports between 1024 and 65534.");

        return (minimum, maximum);
    }

    private static async Task ValidateAdvertisedEndpointAsync(string? configuredHost, string fallbackHost, int port,
        string scheme, string settingName, CancellationToken cancellationToken)
    {
        var host = string.IsNullOrWhiteSpace(configuredHost) ? fallbackHost : configuredHost.Trim();
        var authorityHost = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        if (!Uri.TryCreate($"{scheme}://{authorityHost}:{port}", UriKind.Absolute, out var address) ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 ||
            address.AbsolutePath is not ("" or "/") ||
            !await ApplicationAddressPolicy.IsSupportedHostAsync(address, cancellationToken: cancellationToken))
            throw new InvalidOperationException($"{settingName} must resolve to a valid advertised address.");
    }
}
