using System.Text.Json.Serialization;

namespace Rokat.Application.Persistence;

/// <summary>Supported durable EF Core providers.</summary>
public enum DatabaseProvider
{
    Sqlite = 0,
    MariaDb = 1
}

/// <summary>MariaDb settings bound below <c>Rokat:Database:MariaDb</c>.</summary>
public sealed class MariaDbDatabaseOptions
{
    /// <summary>Provider connection string. It is intentionally excluded from JSON output.</summary>
    [JsonIgnore]
    public string? ConnectionString { get; set; }

    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Database { get; set; }
    public string? User { get; set; }

    /// <summary>MariaDb authentication secret, never included in JSON output.</summary>
    [JsonIgnore]
    public string? Password { get; set; }

    /// <summary>Optional mounted UTF-8 password file; only trailing line endings are removed.</summary>
    [JsonIgnore]
    public string? PasswordFile { get; set; }

    internal bool HasAnySetting => !string.IsNullOrWhiteSpace(ConnectionString)
                                   || !string.IsNullOrWhiteSpace(Host)
                                   || Port is not null
                                   || !string.IsNullOrWhiteSpace(Database)
                                   || !string.IsNullOrWhiteSpace(User)
                                   || !string.IsNullOrWhiteSpace(Password)
                                   || !string.IsNullOrWhiteSpace(PasswordFile);
}

/// <summary>Provider-neutral database configuration and startup validation.</summary>
public sealed class DatabaseOptions
{
    public const string DefaultSqlitePath = "/data/rokat.db";

    /// <summary>Explicit provider name (Sqlite or MariaDb); null enables safe inference.</summary>
    public string? Provider { get; set; }

    /// <summary>Typed alternative for hosts that do not bind provider names as strings.</summary>
    [JsonIgnore]
    public DatabaseProvider? ProviderKind { get; set; }

    /// <summary>Persistent SQLite file path used when SQLite is selected.</summary>
    public string SqlitePath { get; set; } = DefaultSqlitePath;

    /// <summary>Persistent fingerprint key path; defaults under the server secret directory.</summary>
    public string FingerprintKeyFile { get; set; } = "fingerprint-protection.key";

    public MariaDbDatabaseOptions MariaDb { get; set; } = new();

    /// <summary>Resolves and validates provider selection without exposing credentials.</summary>
    public ResolvedDatabaseOptions Resolve()
    {
        if (string.IsNullOrWhiteSpace(SqlitePath) || SqlitePath.Length > 4096)
            throw new InvalidOperationException("Rokat:Database:SqlitePath must be a bounded non-empty path.");
        if (string.IsNullOrWhiteSpace(FingerprintKeyFile) || FingerprintKeyFile.Length > 512 ||
            Path.IsPathRooted(FingerprintKeyFile))
            throw new InvalidOperationException(
                "Rokat:Database:FingerprintKeyFile must be a relative bounded file name.");
        var configured = Provider?.Trim();
        if (string.IsNullOrWhiteSpace(configured) && ProviderKind is { } providerKind)
            configured = providerKind.ToString();
        var mariaDbConfigured = MariaDb?.HasAnySetting == true;
        if (string.IsNullOrWhiteSpace(configured))
            configured = mariaDbConfigured ? "MariaDb" : "Sqlite";

        if (configured.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return mariaDbConfigured
                ? throw new InvalidOperationException("Rokat:Database provider conflicts with MariaDb settings.")
                : new ResolvedDatabaseOptions(DatabaseProvider.Sqlite, SqlitePath, null);
        }

        if (!configured.Equals("MariaDb", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Rokat:Database:Provider must be Sqlite or MariaDb.");

        var mariaDb = RequireMariaDb();
        return new ResolvedDatabaseOptions(DatabaseProvider.MariaDb, SqlitePath, mariaDb.ConnectionString);
    }

    /// <summary>Validates options and throws before HTTP services are started.</summary>
    public void Validate()
    {
        _ = Resolve();
    }

    private MariaDbDatabaseOptions RequireMariaDb()
    {
        if (MariaDb is null || string.IsNullOrWhiteSpace(MariaDb.ConnectionString))
            throw new InvalidOperationException("MariaDb provider requires Rokat:Database:MariaDb:ConnectionString.");
        if (MariaDb.ConnectionString.Length > 8192)
            throw new InvalidOperationException("MariaDb connection settings are too long.");
        if (MariaDb.Port is < 1 or > 65535)
            throw new InvalidOperationException("MariaDb port is invalid.");
        if (MariaDb.PasswordFile is { Length: > 4096 })
            throw new InvalidOperationException("MariaDb password file path is too long.");
        if (!string.IsNullOrEmpty(MariaDb.Password) && !string.IsNullOrWhiteSpace(MariaDb.PasswordFile))
            throw new InvalidOperationException("Configure either MariaDb password or password file.");
        return MariaDb;
    }
}

/// <summary>Resolved provider choice passed to infrastructure adapters.</summary>
public sealed record ResolvedDatabaseOptions(
    DatabaseProvider Provider,
    string SqlitePath,
    [property: JsonIgnore] string? MariaDbConnectionString);
