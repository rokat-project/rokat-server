using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Rokat.Application.Persistence;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Configures durable providers, pooled MariaDB connections and bounded driver timeouts without exposing credentials.</summary>
public sealed class DatabaseProviderAdapter : IDatabaseProviderAdapter
{
    private readonly ResolvedDatabaseOptions _resolved;
    private readonly string? _mariaDbConnectionString;

    public DatabaseProviderAdapter(DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _resolved = options.Resolve();
        if (_resolved.Provider == DatabaseProvider.MariaDb)
            _mariaDbConnectionString =
                BuildMariaDbConnectionString(options.MariaDb, _resolved.MariaDbConnectionString!);
    }

    public DatabaseProvider Provider => _resolved.Provider;

    public void Configure(DbContextOptionsBuilder options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Provider == DatabaseProvider.Sqlite)
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = _resolved.SqlitePath,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate,
                // Shared cache adds table locks that defeat concurrent WAL snapshots.
                Cache = SqliteCacheMode.Private
            };
            options.UseSqlite(builder.ToString());
            return;
        }

        // Constructing a context must not open a network connection to detect its server version.
        options.UseMySql(_mariaDbConnectionString!, new MariaDbServerVersion(new Version(12, 3, 3)));
        options.AddInterceptors(MariaDbTransactionIsolationInterceptor.Instance);
    }

    private static string BuildMariaDbConnectionString(MariaDbDatabaseOptions settings, string connectionString)
    {
        MySqlConnectionStringBuilder builder;
        try
        {
            builder = new MySqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("MariaDb connection settings are invalid.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Host)) builder.Server = settings.Host;
        if (settings.Port is { } port) builder.Port = (uint)port;
        if (!string.IsNullOrWhiteSpace(settings.Database)) builder.Database = settings.Database;
        if (!string.IsNullOrWhiteSpace(settings.User)) builder.UserID = settings.User;
        if (!string.IsNullOrEmpty(settings.Password)) builder.Password = settings.Password;
        if (!string.IsNullOrWhiteSpace(settings.PasswordFile))
        {
            if (!string.IsNullOrEmpty(builder.Password))
                throw new InvalidOperationException(
                    "MariaDb password file conflicts with another configured password.");
            try
            {
                var file = new FileInfo(settings.PasswordFile);
                if (!file.Exists || file.Length is 0 or > 8192)
                    throw new InvalidOperationException(
                        "MariaDb password file must contain a bounded non-empty secret.");
                builder.Password = File.ReadAllText(settings.PasswordFile).TrimEnd('\r', '\n');
                if (builder.Password.Length == 0)
                    throw new InvalidOperationException("MariaDb password file is empty.");
            }
            catch (IOException)
            {
                throw new InvalidOperationException("MariaDb password file is unavailable.");
            }
            catch (UnauthorizedAccessException)
            {
                throw new InvalidOperationException("MariaDb password file is unavailable.");
            }
        }

        if (string.IsNullOrWhiteSpace(builder.Server) || string.IsNullOrWhiteSpace(builder.Database)
                                                      || string.IsNullOrWhiteSpace(builder.UserID) ||
                                                      builder.Database.Length > 64 || builder.Port is 0 or > 65535)
            throw new InvalidOperationException("MariaDb requires a server, database and user with a valid port.");
        if (builder.ConnectionTimeout is 0 or > 120 || builder.DefaultCommandTimeout is 0 or > 300
                                                    || builder.CancellationTimeout is < 1 or > 30 ||
                                                    builder.MaximumPoolSize is < 1 or > 1000)
            throw new InvalidOperationException(
                "MariaDb connection, command, cancellation and pool limits must be finite and bounded.");
        // MySqlConnector discards hard-cancelled sockets; reset retained sessions before pooled reuse.
        builder.Pooling = true;
        builder.ConnectionReset = true;
        builder.GuidFormat = MySqlGuidFormat.Char36;
        builder.PersistSecurityInfo = false;
        builder.AllowUserVariables = false;
        builder.AllowLoadLocalInfile = false;
        return builder.ConnectionString;
    }
}
