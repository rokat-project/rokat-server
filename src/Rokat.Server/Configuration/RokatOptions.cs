using Rokat.Application.Channels;
using Rokat.Application.Diagnostics;
using Rokat.Application.Media;
using Rokat.Application.Persistence;

namespace Rokat.Server.Configuration;

/// <summary>Validates server storage, advertised endpoints, and media configuration supplied by the host.</summary>
public sealed class RokatOptions
{
    public const string SectionName = "Rokat";

    public string Name { get; set; } = "Rokat";
    public string TimeZone { get; set; } = "UTC";
    public string DataDirectory { get; set; } = ".local/server-data";
    public string LogDirectory { get; set; } = ".local/server-logs";
    public string SecretDirectory { get; set; } = ".local/server-secrets";

    /// <summary>Configures the persistent file storage root. Relative paths are resolved below DataDirectory.</summary>
    public FileStorageOptions Files { get; set; } = new();

    public Application.Operations.DataStorageDefaults DataStorage { get; set; } = new();

    /// <summary>Owner-supplied server origin used for connection links and the default media signaling address.</summary>
    public string PublicServerUrl { get; set; } = string.Empty;

    /// <summary>Exact address of the HTTPS proxy that connects to the internal HTTP listener.</summary>
    public string? TrustedProxyIp { get; set; }

    /// <summary>Public UDP address for a Compose installation behind a domain.</summary>
    public string? MediaIp { get; set; }

    /// <summary>Loopback-only health port. Zero requests a port assigned by the operating system.</summary>
    public int ManagementPort { get; set; } = 8081;

    public MediaOptions Media { get; set; } = new();
    public ServerMetricsOptions Metrics { get; set; } = new();
    public DatabaseOptions Database { get; set; } = new();
    public ForumLimits Forums { get; set; } = new();

    public CatalogDestinationOptions Catalog { get; set; } = new();

    public void Validate()
    {
        if (ApplicationAddressPolicy.LanDebugConfigured && !ApplicationAddressPolicy.LanDebugEnabled)
            throw new RokatConfigurationException("ROKAT_LAN_DEBUG_CIDR", "configuration_lan_debug_invalid",
                "Specify a canonical private IPv4 network with prefix length 8 to 30.");

        try
        {
            if (string.IsNullOrWhiteSpace(TimeZone) || TimeZone.Length > 128) throw new ArgumentException();
            TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException
                                              or ArgumentException)
        {
            throw new RokatConfigurationException("Rokat:TimeZone", "configuration_time_zone_invalid",
                "Specify a supported time-zone identifier, for example UTC or Europe/Moscow.", exception);
        }

        if (string.IsNullOrWhiteSpace(Name))
            throw new RokatConfigurationException("Rokat:Name", "configuration_name_invalid",
                "The initial server name must not be blank.");

        if (string.IsNullOrWhiteSpace(DataDirectory))
            throw new RokatConfigurationException("Rokat:DataDirectory", "configuration_data_directory_missing",
                "The data directory must be specified.");

        if (string.IsNullOrWhiteSpace(LogDirectory))
            throw new RokatConfigurationException("Rokat:LogDirectory", "configuration_log_directory_missing",
                "The log directory must be specified.");

        if (string.IsNullOrWhiteSpace(SecretDirectory))
            throw new RokatConfigurationException("Rokat:SecretDirectory", "configuration_secret_directory_missing",
                "The secret directory must be specified.");

        ValidateSection(Files.Validate, "Rokat:Files",
            "Check file size/quota limits, preview budget, upload TTL and executable paths.");
        ValidateSection(DataStorage.Validate, "Rokat:DataStorage",
            "Check retention periods and the free disk threshold.");
        ValidateSection(Forums.Validate, "Rokat:Forums", "MaximumActivePosts must be a positive integer.");

        if (!ApplicationAddressPolicy.TryParseExplicitOrigin(PublicServerUrl, out var publicUrl))
            throw new RokatConfigurationException("Rokat:PublicServerUrl", "configuration_public_origin_invalid",
                "Use an HTTP(S) server origin permitted by the application address policy, without credentials, a path or query parameters.");

        PublicServerUrl = publicUrl.GetLeftPart(UriPartial.Authority);
        Media.PublicUrl = new UriBuilder(publicUrl)
        {
            Scheme = publicUrl.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Port = publicUrl.Port
        }.Uri.AbsoluteUri;

        ValidateSection(Media.Validate, "Rokat:Media",
            "Check the WS(S) media origin, signing credentials and token TTL.");
        ValidateSection(Metrics.Validate, "Rokat:Metrics",
            "Check collection/retention limits and the internal HTTP(S) metrics URL.");
        ValidateSection(Database.Validate, "Rokat:Database",
            "Check provider selection, bounded storage paths and MariaDB connection/password-file configuration.");
    }

    public async Task ValidatePublicEndpointsAsync(CancellationToken cancellationToken = default)
    {
        await ValidatePublicEndpointAsync(PublicServerUrl, "Rokat:PublicServerUrl", cancellationToken, applicationEndpoint: true);
        if (Media.Enabled)
            await ValidatePublicEndpointAsync(Media.PublicUrl, "Rokat:Media:PublicUrl",
                cancellationToken, applicationEndpoint: true);
    }

    private static async Task ValidatePublicEndpointAsync(string value, string setting, CancellationToken cancellationToken,
        bool applicationEndpoint = false)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) ||
            !(applicationEndpoint
                ? await ApplicationAddressPolicy.IsSupportedHostAsync(address, cancellationToken)
                : await ServerAddressPolicy.IsSupportedHostAsync(address, cancellationToken)))
            throw new RokatConfigurationException(setting, "configuration_public_address_invalid",
                "The advertised endpoint must resolve exclusively to IP addresses permitted by its address policy.");
    }

    private static void ValidateSection(Action validate, string setting, string safeDetail)
    {
        try
        {
            validate();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            // Third-party or future validators may include configured values in their messages.
            throw new RokatConfigurationException(setting, "configuration_section_invalid", safeDetail, exception);
        }
    }
}
