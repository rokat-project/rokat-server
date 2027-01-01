using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Persistence;
using Rokat.Infrastructure.Persistence;

using Rokat.Server.Configuration;

namespace Rokat.Server.Operations;

/// <summary>Runs local schema maintenance without starting the web host or initializing server storage.</summary>
internal static class DatabaseMaintenanceCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool IsRequested(string[] args) =>
        args.Any(arg => arg.Equals("--database-check", StringComparison.OrdinalIgnoreCase));

    internal static async Task<int> RunAsync(string[] args)
    {
        var commands = args.Where(arg => arg.Equals("--database-check", StringComparison.OrdinalIgnoreCase)).ToArray();
        var provider = "unknown";
        DatabaseSchemaStatus status;
        if (commands.Length != 1 ||
            args.Any(arg => arg.Equals("--rotate-token-key", StringComparison.OrdinalIgnoreCase) ||
                            arg.Equals("--assign-creator", StringComparison.OrdinalIgnoreCase)))
        {
            status = new DatabaseSchemaStatus(DatabaseSchemaStatus.Unsupported, null,
                DatabaseSchemaManager.BaselineVersion, "Specify exactly one database maintenance command.");
        }
        else
        {
            try
            {
                // Preserve repeated keys and values. The last configured database must also win in maintenance mode.
                var configurationArgs = args.Where(arg => !arg.Equals(commands[0], StringComparison.OrdinalIgnoreCase)).ToArray();
                var builder = WebApplication.CreateBuilder(configurationArgs);
                var settings = builder.Configuration.GetSection(RokatOptions.SectionName).Get<RokatOptions>() ??
                               new RokatOptions();
                var databaseOptions = settings.Database;
                if (databaseOptions.SqlitePath == DatabaseOptions.DefaultSqlitePath)
                    databaseOptions.SqlitePath = Path.Combine(Path.GetFullPath(settings.DataDirectory), "rokat.db");
                var adapter = new DatabaseProviderAdapter(databaseOptions);
                provider = adapter.Provider == DatabaseProvider.Sqlite ? "sqlite" : "mariadb";
                var options = new DbContextOptionsBuilder<RokatDbContext>();
                adapter.Configure(options);
                await using var database = new RokatDbContext(options.Options);
                if (adapter.Provider == DatabaseProvider.Sqlite)
                {
                    // Inspection must not create a missing database, even with an incorrect path.
                    var connection = database.Database.GetDbConnection();
                    var connectionString = new SqliteConnectionStringBuilder(connection.ConnectionString);
                    if (connectionString.DataSource == ":memory:")
                        throw new InvalidOperationException("Maintenance requires a persistent database.");
                    connectionString.Mode = SqliteOpenMode.ReadOnly;
                    connection.ConnectionString = connectionString.ToString();
                }

                var manager = new DatabaseSchemaManager(database);
                status = await manager.InspectAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // Driver exceptions may include connection strings or file paths.
                status = new DatabaseSchemaStatus(DatabaseSchemaStatus.Unsupported, null,
                    DatabaseSchemaManager.BaselineVersion,
                    "Database maintenance failed. Check database availability, permissions and the server logs.");
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            status.Status,
            status.CurrentVersion,
            status.TargetVersion,
            status.Message,
            Provider = provider
        }, JsonOptions));
        return status.Status == DatabaseSchemaStatus.Current ? 0 : 1;
    }
}
