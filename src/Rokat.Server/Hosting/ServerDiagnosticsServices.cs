using Rokat.Application.Diagnostics;
using Rokat.Infrastructure.Diagnostics;
using Rokat.Server.Diagnostics;
using Rokat.Server.Media.Sfu;

namespace Rokat.Server.Hosting;

/// <summary>Registers server resource, database and media metrics collection.</summary>
internal static class ServerDiagnosticsServices
{
    internal static void AddRokatDiagnostics(this IServiceCollection services)
    {
        services.AddSingleton<IServerMetricsStore, MemoryServerMetricsStore>();
        services.AddScoped<ServerMetricsService>();
        services.AddSingleton<ServerMetricsCollectionControl>();
        services.AddScoped<IServerMetricsCollectionSettingsStore, SqliteServerMetricsCollectionSettingsStore>();
        services.AddScoped<ServerMetricsCollectionService>();

        services.AddSingleton<ServerResourceMetrics>();
        services.AddSingleton<ServerActivityMetrics>();
        services.AddScoped<IServerDatabaseMetricsReader, SqliteServerDatabaseMetricsReader>();
        services.AddSingleton<IMediaRoomInventory, SfuMediaInventory>();
        services.AddSingleton<ISfuResourceMetricsReader, SfuResourceMetricsReader>();
        services.AddSingleton<ServerMediaMetricsReader>();
        services.AddHostedService<ServerMetricsWorker>();
    }
}
