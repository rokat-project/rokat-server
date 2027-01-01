using Rokat.Application.Bots;
using Rokat.Infrastructure.Bots;

namespace Rokat.Server.Bots;

/// <summary>Composes persistent bot installation, consent fetching and machine authentication adapters.</summary>
public static class BotInstallationServices
{
    public static IServiceCollection AddRokatBots(this IServiceCollection services, string publicServerOrigin)
    {
        services.AddSingleton(
            new BotInstallationOptions(publicServerOrigin));
        services.AddSingleton<BotRemoteHttp>();
        services.AddSingleton<BotUpdateSignal>();
        services.AddSingleton<IBotAuthenticationBudget, BotAuthenticationBudget>();
        services.AddScoped<IBotAccessStore, EfBotAccessStore>();
        services.AddScoped<BotRetentionStore>();
        services.AddScoped<IBotInstallationService, EfBotInstallationService>();
        services.AddHostedService<BotInstallationWorker>();
        return services;
    }
}
