using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Rokat.Application.Diagnostics;
using Rokat.Application.Network;
using Rokat.Application.Operations;
using Rokat.Application.Persistence;
using Rokat.Contracts.Transport;
using Rokat.Catalog.Catalog;
using Rokat.Infrastructure.Network;
using Rokat.Infrastructure.Operations;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Rokat.Server.Bots;
using Rokat.Server.Catalog;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;
using Rokat.Server.Hosting;
using Rokat.Server.Network;
using Rokat.Server.Operations;
using Serilog;
using Serilog.Events;

if (DatabaseMaintenanceCommand.IsRequested(args))
{
    Environment.ExitCode = await DatabaseMaintenanceCommand.RunAsync(args);
    return;
}

var standaloneCompose = false;
var rotateTokenKey = false;
Guid? assignCreatorProfileId = null;
var instance = new ServerInstance();
var liveLogBuffer = new ServerLogBuffer();
const string logOutputTemplate =
    "[{Timestamp:yyyy-MM-ddTHH:mm:ss.fffzzz} {Level:u3}] [InstanceId={InstanceId}] [RequestId={RequestId}] {Message:lj}{NewLine}";
var startupStage = "configuration-load";
Serilog.ILogger? fileFailureLogger = null;
// Keep a console logger available when configuration loading or the file sink fails.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(outputTemplate: logOutputTemplate)
    .CreateLogger();

try
{
    var configurationArguments = new List<string>();
    for (var index = 0; index < args.Length; index++)
        if (args[index].Equals("--compose", StringComparison.OrdinalIgnoreCase))
        {
            standaloneCompose = true;
        }
        else if (args[index].Equals("--rotate-token-key", StringComparison.OrdinalIgnoreCase))
        {
            if (rotateTokenKey) throw new InvalidOperationException("Specify the key rotation command only once.");
            rotateTokenKey = true;
        }
        else if (args[index].Equals("--assign-creator", StringComparison.OrdinalIgnoreCase))
        {
            if (assignCreatorProfileId.HasValue || index + 1 >= args.Length ||
                !Guid.TryParse(args[++index], out var profileId) || profileId == Guid.Empty)
                throw new InvalidOperationException("Creator recovery requires one existing profile ID.");
            assignCreatorProfileId = profileId;
        }
        else
        {
            configurationArguments.Add(args[index]);
        }

    if (rotateTokenKey && assignCreatorProfileId.HasValue)
        throw new InvalidOperationException("Run one local maintenance command at a time.");
    args = [.. configurationArguments];

    var bootstrapConfiguration = new ConfigurationBuilder()
        .SetBasePath(Directory.GetCurrentDirectory())
        .AddJsonFile("appsettings.json", true)
        .AddEnvironmentVariables()
        .AddCommandLine(args)
        .Build();
    startupStage = "logging-initialize";
    var logDirectory = bootstrapConfiguration["Rokat:LogDirectory"] ?? ".local/server-logs";
    Directory.CreateDirectory(Path.GetFullPath(logDirectory));
    fileFailureLogger = new LoggerConfiguration()
        .MinimumLevel.Warning()
        .Enrich.With(instance)
        .WriteTo.Console(outputTemplate: logOutputTemplate)
        .WriteTo.Sink(liveLogBuffer)
        .CreateLogger();
    var fileLogger = new LoggerConfiguration()
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        // Framework request/exception events may contain query strings or exception text.
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Fatal)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Fatal)
        .Enrich.FromLogContext()
        .Enrich.With(instance)
        .WriteTo.Console(outputTemplate: logOutputTemplate)
        .WriteTo.Sink(liveLogBuffer)
        .WriteTo.Fallible(wrapped => wrapped.File(
                Path.Combine(Path.GetFullPath(logDirectory), "server-.log"),
                rollingInterval: RollingInterval.Day,
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                retainedFileCountLimit: 14,
                shared: false,
                outputTemplate: logOutputTemplate),
            new RollingFileFailureListener(fileFailureLogger))
        .CreateLogger();
    var consoleLogger = Log.Logger;
    Log.Logger = fileLogger;
    (consoleLogger as IDisposable)?.Dispose();
    startupStage = "configuration-load";
    var builder = WebApplication.CreateBuilder(args);
    startupStage = "services-register";
    builder.Services.AddSerilog();
    builder.Services.AddSingleton(liveLogBuffer);
    builder.Services.AddRokatHttp();
    startupStage = "configuration-validate";
    var maintenanceCommand = rotateTokenKey || assignCreatorProfileId.HasValue;
    var startup = new ServerStartupSettings(builder.Configuration, standaloneCompose, maintenanceOnly: maintenanceCommand);
    var settings = startup.Server;
    var directMessageNetwork = startup.DirectMessages;
    if (!maintenanceCommand)
    {
        await settings.ValidatePublicEndpointsAsync();
        await directMessageNetwork.ValidateAsync(settings.PublicServerUrl);
        await startup.Ice.ValidateEndpointsAsync();
        builder.AddRokatTransport(settings);
    }

    startupStage = "storage-initialize";
    var dataDirectory = Path.GetFullPath(settings.DataDirectory);
    Directory.CreateDirectory(dataDirectory);
    // Keep request-buffer files owned by this instance so abandoned multipart buffers can be reclaimed safely.
    var requestTempDirectory = Path.Combine(dataDirectory, "http-temp");
    Directory.CreateDirectory(requestTempDirectory);
    Environment.SetEnvironmentVariable("ASPNETCORE_TEMP", requestTempDirectory);
    if (string.IsNullOrWhiteSpace(settings.Files.RootDirectory))
        settings.Files.RootDirectory = Path.Combine(dataDirectory, "files");
    else if (!Path.IsPathRooted(settings.Files.RootDirectory))
        settings.Files.RootDirectory = Path.GetFullPath(Path.Combine(dataDirectory, settings.Files.RootDirectory));
    Directory.CreateDirectory(settings.Files.RootDirectory);
    builder.Services.AddRokatFiles(settings);
    var databaseOptions = settings.Database;
    if (databaseOptions.SqlitePath == DatabaseOptions.DefaultSqlitePath)
        databaseOptions.SqlitePath = Path.Combine(dataDirectory, "rokat.db");
    startupStage = "database-configure";
    var providerAdapter = new DatabaseProviderAdapter(databaseOptions);
    startupStage = "services-register";
    builder.Services.AddSingleton(databaseOptions);
    builder.Services.AddSingleton<IDatabaseProviderAdapter>(providerAdapter);
    builder.Services.AddSingleton<PresenceChangeJournal>();
    builder.Services.AddSingleton<TextEventOutboxSignal>();
    builder.Services.AddSingleton<DatabaseMaintenanceGate>();
    builder.Services.AddSingleton<DatabaseMaintenanceConnectionInterceptor>();
    builder.Services.AddScoped<SqliteCompactionService>();
    builder.Services.AddDbContext<RokatDbContext>((services, options) =>
    {
        providerAdapter.Configure(options);
        if (providerAdapter.Provider == DatabaseProvider.Sqlite)
            options.AddInterceptors(services.GetRequiredService<DatabaseMaintenanceConnectionInterceptor>());
    });
    builder.Services.AddSingleton(settings);
    builder.Services.AddSingleton(directMessageNetwork);
    builder.Services.AddSingleton(settings.Catalog);
    builder.Services.AddSingleton<PublicNetworkIconCache>();
    builder.Services.AddSingleton<ICatalogPublicationSource, CatalogPublicationSource>();
    builder.Services.AddSingleton(new CatalogPublicationStateStore(settings.SecretDirectory));
    builder.Services.AddHttpClient(CatalogPublicationWorker.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = CatalogPinnedHttpConnection.ConnectAsync
        });
    if (!ApplicationAddressPolicy.LanDebugEnabled)
        builder.Services.AddHostedService<CatalogPublicationWorker>();
    builder.Services.AddSingleton<ServerSetupTiming>();
    builder.Services.AddHttpClient(ServerInstallationWorker.HttpClientName, client =>
        client.Timeout = TimeSpan.FromSeconds(15))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        });
    builder.Services.AddHostedService<ServerInstallationWorker>();
    builder.Services.AddSingleton(settings.Files);
    builder.Services.AddSingleton(settings.DataStorage);
    builder.Services.AddSingleton<StorageCleanupDiagnostics>();
    builder.Services.AddSingleton(settings.Metrics);
    builder.Services.AddSingleton(instance);
    builder.Services.AddRokatDiagnostics();
    builder.Services.AddRokatSecurity(settings, dataDirectory, databaseOptions);
    builder.Services.Replace(ServiceDescriptor.Singleton<AvatarFileStorage>(provider =>
        new AvatarFileStorage(Path.Combine(dataDirectory, "avatars"),
            provider.GetRequiredService<ILogger<AvatarFileStorage>>())));
    builder.Services.AddScoped<DatabaseInitializer>();
    builder.Services.AddSingleton(new Rokat.Application.Operations.ServerRuntimeSettingsDefaults(
        startup.Gateway.RoomCapacity, startup.Gateway.MaximumRooms, startup.Gateway.MaximumPeers,
        settings.Forums.MaximumActivePosts, settings.TimeZone));
    builder.Services.AddScoped<IServerSettingsReader>(services => new SqliteServerSettingsReader(
        services.GetRequiredService<RokatDbContext>(), services.GetService<TimeProvider>(), new Uri(settings.PublicServerUrl)));
    builder.Services.AddScoped<INetworkSpaceAdmission, Rokat.Server.Files.NetworkDatabaseDiskAdmission>();
    builder.Services.AddScoped<INetworkStore, NetworkStore>();
    builder.Services.AddScoped<NetworkChangePublisher>();
    builder.Services.AddHostedService<NetworkExpiryWorker>();
    builder.Services.AddScoped<IServerAppearanceStore, SqliteServerAppearanceStore>();
    builder.Services.AddScoped<SqliteServerSetupStore>();
    builder.Services.AddScoped<ServerAppearanceService>();
    builder.Services.AddScoped(services => new ServerInfoService(
        services.GetRequiredService<IServerSettingsReader>(),
        services.GetRequiredService<ServerRuntimeSettingsControl>(),
        IncomingWebhookEndpoints.ExternalOrigin(
            services.GetRequiredService<Rokat.Infrastructure.Bots.BotInstallationOptions>()) is not null));
    builder.Services.AddRokatChannels(settings);
    builder.Services.AddRokatMedia(settings, startup.Gateway, startup.Ice);
    builder.Services.AddRokatBots(settings.PublicServerUrl)
        .AddRokatBotRuntime()
        .AddRokatBotResources()
        .AddScoped<Rokat.Infrastructure.Bots.AutomationAvatarService>();

    startupStage = "host-build";
    var app = builder.Build();
    startupStage = "credentials-lock";
    // Local credential commands and the API hold the same exclusive secret-volume lease.
    await using var tokenCredentialLifetime =
        app.Services.GetRequiredService<TokenDigestKeyStore>().AcquireServerLifetimeLock();
    if (rotateTokenKey)
    {
        startupStage = "credentials-rotate";
        // Persisted key generations allow startup to finish an interrupted rotation.
        await using var rotationScope = app.Services.CreateAsyncScope();
        var initializer = rotationScope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
        await initializer.InitializeAsync(settings.Name, CancellationToken.None);
        rotationScope.ServiceProvider.GetRequiredService<TokenDigestKeyStore>().Rotate();
        await initializer.InitializeAsync(settings.Name, CancellationToken.None);
        Console.WriteLine(
            $"Token digest key rotated: {rotationScope.ServiceProvider.GetRequiredService<TokenDigestKeyStore>().FilePath}");
        return;
    }

    if (assignCreatorProfileId is { } creatorProfileId)
    {
        startupStage = "creator-recovery";
        await using var recoveryScope = app.Services.CreateAsyncScope();
        var initializer = recoveryScope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
        await initializer.InitializeAsync(settings.Name, CancellationToken.None);
        await recoveryScope.ServiceProvider.GetRequiredService<CreatorRecoveryService>()
            .AssignAsync(creatorProfileId, CancellationToken.None);
        await initializer.InitializeAsync(settings.Name, CancellationToken.None);
        Console.WriteLine($"Creator assigned to profile {creatorProfileId:D}.");
        return;
    }

    await using (var scope = app.Services.CreateAsyncScope())
    {
        startupStage = "database-initialize";
        await StartupIdentityDiagnostics.InitializeAsync(scope.ServiceProvider.GetRequiredService<DatabaseInitializer>(),
            settings.Name, instance, () => app.Services.GetRequiredService<TransportKeys>(),
            Log.Logger, app.Lifetime.ApplicationStopping);
        var runtimeSettings = await scope.ServiceProvider.GetRequiredService<RokatDbContext>().ServerSettings
            .AsNoTracking().SingleAsync(app.Lifetime.ApplicationStopping);
        var runtimeControl = app.Services.GetRequiredService<Rokat.Application.Operations.ServerRuntimeSettingsControl>();
        runtimeControl.Apply(runtimeSettings.RuntimeSettingsVersion, runtimeSettings.MaximumVoiceParticipantsPerRoom,
            runtimeSettings.MaximumActiveVoiceRooms, runtimeSettings.MaximumActiveVoicePeers,
            runtimeSettings.MaximumActiveForumTopics, runtimeSettings.DefaultBotTimeZone);
        app.Services.GetRequiredService<Rokat.Application.Channels.ForumLimits>().MaximumActivePosts =
            runtimeSettings.MaximumActiveForumTopics;
        startupStage = "diagnostics-initialize";
        app.Services.GetRequiredService<ServerMetricsCollectionControl>().Initialize(
            await scope.ServiceProvider.GetRequiredService<IServerMetricsCollectionSettingsStore>()
                .ReadAsync(app.Lifetime.ApplicationStopping));
        startupStage = "media-cleanup";
        await scope.ServiceProvider.GetRequiredService<Rokat.Infrastructure.Channels.TemporaryRoomPurger>()
            .DeleteAllAsync(app.Lifetime.ApplicationStopping);
    }

    Log.Information("Server database initialized");
    startupStage = "profile-index-initialize";
    await app.Services.GetRequiredService<ProfileMediaSizeIndex>()
        .RefreshPendingAsync(app.Lifetime.ApplicationStopping);

    startupStage = "api-register";
    app.MapRokatApi(settings);
    app.Lifetime.ApplicationStarted.Register(() => Log.Information("Server started"));
    app.Lifetime.ApplicationStopped.Register(() => Log.Information("Server stopped"));
    if (standaloneCompose)
    {
        startupStage = "sfu-credentials";
        startup.PublishSfuSettings("/run/rokat");
    }
    startupStage = "http-start";
    await app.RunAsync();
}
catch (TokenCredentialVolumeInUseException)
{
    Log.Fatal("The server secret volume is in use. Stop the server before running a local maintenance command.");
    Environment.ExitCode = 1;
}
catch (Exception exception)
{
    StartupFailureDiagnostics.Report(Log.Logger, startupStage, exception);
    Environment.ExitCode = 1;
}
finally
{
    await Log.CloseAndFlushAsync();
    (fileFailureLogger as IDisposable)?.Dispose();
}
