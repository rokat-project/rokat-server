using Rokat.Application.Persistence;
using Rokat.Application.Security;
using Rokat.Infrastructure.Operations;
using Rokat.Infrastructure.Security;
using Rokat.Server.Configuration;
using Rokat.Server.Realtime;
using Rokat.Server.Security;
using Rokat.Contracts.Transport;

namespace Rokat.Server.Hosting;

/// <summary>Registers credentials, profile state, administrative commands and presence updates.</summary>
internal static class ServerSecurityServices
{
    internal static void AddRokatSecurity(this IServiceCollection services, RokatOptions settings,
        string dataDirectory, DatabaseOptions databaseOptions)
    {
        services.AddSingleton(new SecurityServiceOptions());
        services.AddSingleton(_ => new SetupPasswordFileStore(settings.SecretDirectory));
        services.AddSingleton(_ => TransportKeyFile.Load(settings.SecretDirectory));
        services.AddScoped<CreatorRecoveryService>();
        services.AddSingleton<IFingerprintProtection>(_ =>
            new FingerprintProtection(settings.SecretDirectory, databaseOptions.FingerprintKeyFile));
        services.AddSingleton<ISecretHasher, PasswordHasherAdapter>();
        services.AddSingleton(_ => new TokenDigestKeyStore(settings.SecretDirectory));
        services.AddSingleton<ITokenDigest, HmacTokenDigest>();
        services.AddSingleton<ITokenGenerator, RandomTokenGenerator>();
        services.AddScoped<ISecurityStore, SqliteSecurityStore>();
        services.AddScoped<IConnectionLinkStore, EfConnectionLinkStore>();
        services.AddSingleton<ConnectionLinkGate>();
        services.AddScoped<ConnectionLinkService>();
        services.AddScoped<EfBanStore>();
        services.AddScoped<IBanAdmission>(sp => sp.GetRequiredService<EfBanStore>());
        services.AddScoped<ISessionFingerprintRecorder>(sp => sp.GetRequiredService<EfBanStore>());
        services.AddScoped<ISessionTechnicalInfoReader>(sp => sp.GetRequiredService<EfBanStore>());
        services.AddScoped<IBanManagement>(sp => sp.GetRequiredService<EfBanStore>());
        services.AddScoped<IProfileDeviceHistory>(sp => sp.GetRequiredService<EfBanStore>());
        services.AddScoped<ConnectionService>();
        services.AddSingleton<ConnectionAttemptRegistry>();
        services.AddHostedService(sp => sp.GetRequiredService<ConnectionAttemptRegistry>());
        services.AddScoped<SessionService>();
        services.AddScoped<UserDeviceStore>();
        services.AddSingleton(_ => new AvatarFileStorage(Path.Combine(dataDirectory, "avatars")));
        services.AddSingleton<ProfileMediaSizeIndex>();
        services.AddScoped<IProfileStore, SqliteProfileStore>();
        services.AddScoped<IProfileRemovalStore, SqliteProfileRemovalStore>();
        services.AddScoped<ProfileRemovalService>();
        services.AddScoped<IProfileAdminRemovalStore, EfProfileAdminRemovalStore>();
        services.AddScoped<IProfileAdminRemovalCleanup, EfProfileAdminRemovalCleanup>();
        services.AddScoped<ProfileAdminRemovalService>();
        services.AddHostedService<AvatarRetentionWorker>();
        services.AddScoped<UserRetentionStore>();
        services.AddHostedService<UserRetentionWorker>();
        services.AddScoped<SecurityHistoryRetentionStore>();
        services.AddHostedService<SecurityHistoryRetentionWorker>();
        services.AddSingleton<NewsActivityCleanupCursor>();
        services.AddScoped<ServiceDataRetentionStore>();
        services.AddHostedService<ServiceDataRetentionWorker>();
        services.AddScoped<ProfilePresenceAudience>();
        services.AddScoped<ProfilePresencePublisher>();
        services.AddHostedService<ProfilePresenceWorker>();
        services.AddSingleton<GameActivityRegistry>();
        services.AddSingleton<ProfileActivityRegistry>();
        services.AddHostedService<GameActivityWorker>();
        services.AddScoped<AdministrationService>();
        services.AddScoped<NewsFeedReader>();
        services.AddScoped<NewsSettingsStore>();
    }
}
