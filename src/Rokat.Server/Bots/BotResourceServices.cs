using Rokat.Infrastructure.Bots;

namespace Rokat.Server.Bots;

/// <summary>Composes finite bot resource grants, filtered event recovery and independent incoming webhook integrations.</summary>
public static class BotResourceServices
{
    public static IServiceCollection AddRokatBotResources(this IServiceCollection services)
    {
        services.AddSingleton<BotEphemeralTypingState>();
        services.AddSingleton<BotEphemeralSnapshotIdentities>();
        services.AddScoped<Rokat.Application.Bots.IBotResourceEphemeralSource, BotResourceEphemeralSource>();
        services.AddSingleton<BotMediaMutationGate>();
        services.AddScoped<BotMediaCommandService>();
        services.AddSingleton<Rokat.Application.Bots.IBotChannelDeletionNotifier, Realtime.ChannelDeletionNotifier>();
        services.AddScoped<EfBotResourceService>();
        services.AddScoped<EfBotResourceEvents>();
        services.AddScoped<EfIncomingWebhookService>();
        services.AddHostedService<BotResourceRetentionWorker>();
        return services;
    }
}
