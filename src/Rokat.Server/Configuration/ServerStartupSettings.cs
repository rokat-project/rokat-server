using System.Net;
using System.Net.Sockets;
using Rokat.Server.Media.Sfu;

namespace Rokat.Server.Configuration;

/// <summary>Binds explicit settings over the defaults of the selected deployment and validates one media configuration.</summary>
internal sealed class ServerStartupSettings
{
    internal RokatOptions Server { get; } = new();
    internal DirectMessageNetworkOptions DirectMessages { get; } = new();
    internal SfuGatewayOptions Gateway { get; }
    internal SfuIceServers Ice { get; }
    internal ComposeMediaSecrets? ComposeSecrets { get; }

    internal ServerStartupSettings(IConfiguration configuration, bool compose, bool maintenanceOnly = false)
    {
        if (compose)
        {
            Server.SecretDirectory = "/data/secrets";
            Server.Media.Enabled = true;
            Server.Metrics.SfuPrometheusUrl = "http://127.0.0.1:5091/metrics";
            Server.Metrics.CollectContainerNetwork = true;
            DirectMessages.StunPort = 3478;
            DirectMessages.TurnUdpPort = 3478;
        }

        configuration.GetSection(RokatOptions.SectionName).Bind(Server);
        configuration.GetSection(DirectMessageNetworkOptions.SectionName).Bind(DirectMessages);
        if (compose && maintenanceOnly)
        {
            // These commands use the same paths and database defaults but never start media.
            Server.Media.Enabled = false;
            Server.Validate();
            Gateway = SfuGatewayOptions.FromSettings(name =>
                name is "ROKAT_SFU_MAX_ROOMS" or "ROKAT_SFU_MAX_PEERS" or "ROKAT_SFU_ROOM_CAPACITY"
                    ? configuration[name] : null);
            Ice = SfuIceServers.FromSettings(_ => null);
            return;
        }

        if (compose)
        {
            try
            {
                ComposeSecrets = ComposeMediaSecrets.LoadOrCreate(Server.SecretDirectory, Server.Media.ApiSecret,
                    configuration["ROKAT_SFU_TOKEN"], configuration["ROKAT_SFU_TURN_SECRET"]);
            }
            catch (InvalidOperationException exception)
            {
                throw new RokatConfigurationException("Rokat:SecretDirectory", "configuration_compose_media_credentials",
                    "Check permissions and overrides. Restore a damaged compose-media-keys file from the matching backup.", exception);
            }
            Server.Media.ApiSecret = ComposeSecrets.ApiSecret;
        }

        Server.Validate();
        if (ComposeSecrets is { } secrets)
        {
            var origin = new Uri(Server.PublicServerUrl);
            if (origin.Scheme == "http" && Server.MediaIp is not null && Server.MediaIp != origin.Host)
                throw new RokatConfigurationException("Rokat:MediaIp", "configuration_media_ip_mismatch",
                    "Noise uses the public IPv4 from the server address. Remove the separate media IP.");
            if (origin.Scheme == "https" && origin.HostNameType != UriHostNameType.Dns)
                throw new RokatConfigurationException("Rokat:PublicServerUrl", "configuration_proxy_domain_required",
                    "Use a public HTTPS domain for Caddy or an HTTP IPv4 address for Noise.");
            var mediaIp = origin.Scheme == "http" ? origin.Host : Server.MediaIp;
            if (!IPAddress.TryParse(mediaIp, out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != mediaIp ||
                !ServerAddressPolicy.IsSupportedAddress(address))
                throw new RokatConfigurationException("Rokat:MediaIp", "configuration_media_ip_invalid",
                    "Specify the public IPv4 for media, or use a public IPv4 in the Noise server address.");
            Server.MediaIp = address.ToString();
            DirectMessages.StunHost ??= Server.MediaIp;
            DirectMessages.TurnHost ??= Server.MediaIp;
            var (first, last) = DirectMessages.ParseTurnRelayPortRange();
            if (first <= 7882 && last >= 7882 || first <= 3478 && last >= 3478)
                throw new RokatConfigurationException("DirectMessages:TurnRelayPortRange", "configuration_relay_overlap",
                    "The TURN relay range must exclude the SFU and TURN listener ports.");

            if (configuration["ROKAT_SFU_SOURCE_COUNT"] is not (null or "4") ||
                configuration["ROKAT_SFU_PROFILE"] is not (null or "media"))
                throw new RokatConfigurationException("ROKAT_SFU_PROFILE", "configuration_sfu_profile_invalid",
                    "Compose uses the media profile with four sources. Remove conflicting SFU overrides.");

            string? Read(string name) => name switch
            {
                "ROKAT_SFU_TOKEN" => secrets.SfuToken,
                "ROKAT_SFU_TURN_SECRET" => secrets.TurnSecret,
                "ROKAT_SFU_URL" => configuration[name] ?? "ws://127.0.0.1:5091/rtc",
                "ROKAT_SFU_SOURCE_COUNT" => "4",
                "ROKAT_SFU_STUN_URLS" => configuration[name] ?? $"stun:{DirectMessages.StunHost}:{DirectMessages.StunPort}",
                "ROKAT_SFU_TURN_URLS" => configuration[name] ?? DefaultTurnUrls(configuration["ROKAT_TURN_TLS_HOST"] ?? origin.Host, configuration["ROKAT_TURN_TLS_PORT"]),
                _ => configuration[name]
            };

            Gateway = SfuGatewayOptions.FromSettings(Read);
            Ice = SfuIceServers.FromSettings(Read);
        }
        else
        {
            Gateway = SfuGatewayOptions.FromEnvironment();
            Ice = SfuIceServers.FromEnvironment();
        }

        if (Server.Media.Enabled && !Gateway.Enabled)
            throw new InvalidOperationException("Media is enabled but the Rokat SFU gateway token is not configured.");
        if (DirectMessages.TurnUdpPort > 0) Ice.ValidateFileRelayConfiguration();
    }

    /// <summary>Pass the validated configuration and only the two SFU credentials to its read-only mount.</summary>
    internal void PublishSfuSettings(string directory)
    {
        var keys = ComposeSecrets ?? throw new InvalidOperationException("Compose credentials are required.");
        keys.Publish(directory);
        ComposeMediaSecrets.PublishFile(directory, "sfu-settings", FormattableString.Invariant(
            $"{Server.MediaIp}\n{Gateway.MaximumRooms}\n{Gateway.RoomCapacity}\n{DirectMessages.TurnRelayPortRange}\n"));
    }

    private string DefaultTurnUrls(string host, string? tlsPort)
    {
        var udp = $"turn:{DirectMessages.TurnHost}:{DirectMessages.TurnUdpPort}?transport=udp";
        if (tlsPort is null or "" or "0") return udp;
        if (IPAddress.TryParse(host, out _) || !ushort.TryParse(tlsPort, out var port) || port == 0)
            throw new InvalidOperationException("TURN/TLS requires a public domain and valid TCP port.");
        return $"{udp},turns:{host}:{port}?transport=tcp";
    }
}
