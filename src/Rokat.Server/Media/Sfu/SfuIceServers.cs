using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Rokat.Server.Media.Sfu;

/// <summary>Advertises operator-configured ICE servers and issues expiring TURN credentials after admission.</summary>
public sealed class SfuIceServers
{
    private static readonly TimeSpan CredentialLifetime = TimeSpan.FromHours(1);
    private readonly string[] _stunUrls;
    private readonly string[] _turnUrls;
    private readonly byte[]? _secret;
    private readonly string _policy;
    private readonly TimeProvider _clock;

    private SfuIceServers(string[] stunUrls, string[] turnUrls, byte[]? secret, string policy, TimeProvider clock)
    {
        _stunUrls = stunUrls;
        _turnUrls = turnUrls;
        _secret = secret;
        _policy = policy;
        _clock = clock;
    }

    public static SfuIceServers FromEnvironment(TimeProvider? clock = null) =>
        FromSettings(Environment.GetEnvironmentVariable, clock);

    internal static SfuIceServers FromSettings(Func<string, string?> read, TimeProvider? clock = null)
    {
        const string stunSetting = "ROKAT_SFU_STUN_URLS";
        const string turnSetting = "ROKAT_SFU_TURN_URLS";
        var stunUrls = ReadUrls(read, stunSetting, turn: false);
        var turnUrls = ReadUrls(read, turnSetting, turn: true);
        var rawSecret = read("ROKAT_SFU_TURN_SECRET");
        var secret = string.IsNullOrEmpty(rawSecret) ? null : Encoding.UTF8.GetBytes(rawSecret);
        if (turnUrls.Length > 0 && (secret is null || secret.Length < 32))
            throw new InvalidOperationException("SFU TURN requires a shared secret of at least 32 bytes.");
        var policy = read("ROKAT_SFU_ICE_POLICY") ?? "all";
        if (policy is not ("all" or "relay") || (policy == "relay" && turnUrls.Length == 0))
            throw new InvalidOperationException("SFU ICE policy must be 'all', or 'relay' with a configured TURN URL.");
        return new SfuIceServers(stunUrls, turnUrls, secret, policy, clock ?? TimeProvider.System);
    }

    /// <summary>Checks the advertised ICE endpoints against the current application address policy.</summary>
    public static Task ValidatePublicEndpointsAsync(CancellationToken cancellationToken = default) =>
        FromEnvironment().ValidateEndpointsAsync(cancellationToken);

    internal async Task ValidateEndpointsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var url in _stunUrls.Concat(_turnUrls))
        {
            var authority = url[(url.IndexOf(':') + 1)..];
            if (!Uri.TryCreate("http://" + authority, UriKind.Absolute, out var endpoint) ||
                !await ApplicationAddressPolicy.IsSupportedHostAsync(endpoint, cancellationToken: cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("SFU ICE URLs must resolve exclusively to addresses permitted by the application endpoint policy.");
        }
    }

    public SfuClientIceOptions Create(Guid userId)
    {
        var stun = _stunUrls.Length == 0 ? null : new SfuIceServer(_stunUrls);
        if (_turnUrls.Length == 0) return new SfuClientIceOptions(stun is null ? [] : [stun], _policy);

        var (username, credential) = CreateCredential("rtc", userId);
        var turn = new SfuIceServer(_turnUrls, username, credential);
        return new SfuClientIceOptions(stun is null ? [turn] : [stun, turn], _policy);
    }

    internal void ValidateFileRelayConfiguration()
    {
        if (_secret is not { Length: >= 32 })
            throw new InvalidOperationException(
                "ROKAT_SFU_TURN_SECRET must contain at least 32 bytes when the SFU provides direct-message TURN.");
    }

    internal (string Username, string Credential) CreateFileRelayCredential(Guid userId) =>
        CreateCredential("file", userId);

    private (string Username, string Credential) CreateCredential(string purpose, Guid userId)
    {
        var expires = (_clock.GetUtcNow() + CredentialLifetime).ToUnixTimeSeconds();
        // The embedded TURN server recognizes file and media grants by their purpose and delimiter.
        var separator = purpose == "file" ? "." : ":";
        var username = expires.ToString(CultureInfo.InvariantCulture) + separator + purpose + "-" + userId.ToString("N");
        var password = HMACSHA1.HashData(_secret!, Encoding.UTF8.GetBytes(username));
        return (username, Convert.ToBase64String(password));
    }

    private static string[] ReadUrls(Func<string, string?> read, string setting, bool turn)
    {
        var configured = read(setting)?
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (configured.Length > 8) throw new InvalidOperationException($"{setting} supports at most eight URLs.");
        var canonical = new string[configured.Length];
        for (var i = 0; i < configured.Length; i++)
        {
            if (!TryCanonicalize(configured[i], turn, out var value))
                throw new InvalidOperationException($"{setting} contains an invalid ICE URL.");
            canonical[i] = value;
        }
        return [.. canonical.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool TryCanonicalize(string value, bool turn, out string canonical)
    {
        canonical = string.Empty;
        var delimiter = value.IndexOf(':');
        if (delimiter < 0) return false;
        var scheme = value[..delimiter].ToLowerInvariant();
        if (turn ? scheme is not ("turn" or "turns") : scheme != "stun") return false;
        var authority = value[(delimiter + 1)..];
        if (authority.StartsWith("//", StringComparison.Ordinal)) authority = authority[2..];
        if (!Uri.TryCreate("http://" + authority, UriKind.Absolute, out var target) ||
            target.Host.Length == 0 || target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            target.AbsolutePath != "/" || target.Port == 0 || !ApplicationAddressPolicy.IsSupportedHost(target))
            return false;
        if ((!turn && target.Query.Length != 0) ||
            (turn && target.Query is not ("" or "?transport=udp" or "?transport=tcp")) ||
            (scheme == "turns" && target.Query == "?transport=udp"))
            return false;

        var port = target.IsDefaultPort && !AuthoritySpecifiesPort(authority)
            ? scheme == "turns" ? 5349 : 3478
            : target.Port;
        var transport = turn && target.Query.Length == 0
            ? scheme == "turns" ? "?transport=tcp" : "?transport=udp"
            : target.Query;
        canonical = scheme + ":" + target.Host + ":" + port.ToString(CultureInfo.InvariantCulture) + transport;
        return true;
    }

    private static bool AuthoritySpecifiesPort(string authority)
    {
        var end = authority.IndexOf('?');
        var hostAndPort = end < 0 ? authority : authority[..end];
        return hostAndPort.LastIndexOf(':') > hostAndPort.LastIndexOf(']');
    }
}

public sealed record SfuIceServer(string[] Urls,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Username = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Credential = null);
public sealed record SfuClientIceOptions(SfuIceServer[] IceServers, string IceTransportPolicy);
