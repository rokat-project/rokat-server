using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Rokat.Server.Channels;
using Rokat.Server.Configuration;
using Rokat.Server.Realtime;

namespace Rokat.Server.Hosting;

/// <summary>Registers text channels, permissions, roles and durable realtime delivery.</summary>
internal static class ServerChannelServices
{
    internal static void AddRokatChannels(this IServiceCollection services, RokatOptions settings)
    {
        services
            .AddScoped<Application.Moderation.IAutoModStore, Infrastructure.Moderation.EfAutoModStore>();
        services.AddHostedService<AutoModDeliveryWorker>();
        services.AddSingleton<BotProposalSignal>();
        services.AddHostedService<BotProposalDeliveryWorker>();
        services.AddScoped<ITextChannelStore, SqliteTextChannelStore>();
        services.AddScoped<DirectMessageStore>();
        services.AddScoped<ProfileSyncStore>();
        services.AddSingleton<DirectMessageWatcherRegistry>();
        services.AddSingleton<DirectInvitationRegistry>();
        services.AddSingleton<DeviceSyncWindows>();
        services.AddHostedService<DirectInvitationWorker>();
        services.AddHostedService<DirectMessageRetentionWorker>();
        services.AddScoped<IForumStore, SqliteForumStore>();
        services.AddSingleton(settings.Forums);
        services.AddSingleton<Application.Operations.ServerRuntimeSettingsControl>();
        services.AddScoped<IServerEmojiStore, SqliteServerEmojiStore>();
        services.AddScoped<ForumService>();
        services.AddSingleton<IForumDeletionNotifier, ChannelDeletionNotifier>();
        services.AddHostedService<ForumArchiveWorker>();
        services.AddScoped<IMessageSearchStore, SqliteMessageSearchStore>();
        services.AddScoped<MessageSearchService>();
        services.AddScoped<IChatFeatureStore, SqliteChatFeatureStore>();
        services.AddSingleton<ILinkPreviewFetcher, PublicLinkPreviewFetcher>();
        services.AddScoped<MessageLinkPreviewService>();
        services.AddScoped<IVoiceMessageValidator>(sp => new FfmpegVoiceMessageValidator(
            sp.GetRequiredService<RokatDbContext>(), sp.GetRequiredService<IFileBlobStore>(),
            settings.Files.FfmpegPath, settings.Files.FfprobePath));
        services.AddHostedService<PollDeadlineWorker>();
        services.AddScoped<ITextReactionStore, SqliteTextReactionStore>();
        services.AddScoped<IChannelAuthorizationStore, SqliteChannelAuthorizationStore>();
        services.AddScoped<IRealtimeAudienceStore, EfRealtimeAudienceStore>();
        services.AddScoped<RealtimeAudienceService>();
        services.AddScoped<ChannelAuthorizationService>();
        services.AddScoped<IChannelManagementStore, SqliteChannelManagementStore>();
        services.AddScoped<TemporaryRoomPurger>();
        services.AddSingleton<ITemporaryRoomDeletionNotifier, ChannelDeletionNotifier>();
        services.AddSingleton<ITemporaryRoomUploadCleaner, Files.TemporaryRoomUploadCleaner>();
        services.AddScoped<ChannelManagementService>();
        services.AddScoped<IChannelDeletionStore, SqliteChannelDeletionStore>();
        services.AddScoped<ChannelDeletionService>();
        services.AddSingleton<IManagedChannelDeletionNotifier, ChannelDeletionNotifier>();
        services.AddScoped<IChannelRoleStore, SqliteChannelRoleStore>();
        services.AddScoped<RoleAssignmentService>();
        services.AddScoped<IRoleDefinitionStore, SqliteRoleDefinitionStore>();
        services.AddScoped<IProfileKickStore, EfProfileKickStore>();
        services.AddScoped<ProfileKickService>();
        services.AddScoped<RoleManagementService>();
        services.AddScoped<IChannelOverwriteStore, SqliteChannelOverwriteStore>();
        services.AddScoped<ChannelOverwriteService>();
        services.AddScoped<IChannelManagementReadStore, SqliteChannelManagementReadStore>();
        services.AddScoped<ChannelManagementReadService>();
        services.AddScoped<ChannelSettingsService>();
        services.AddScoped<IAdministrationChannelReader, SqliteAdministrationChannelReader>();
        services.AddScoped<AdministrationChannelService>();
        services.AddScoped<ITextRetentionStore, SqliteTextRetentionStore>();
        services.AddScoped<EventQueueRetentionStore>();
        services.AddScoped<IMessageHistoryCleanupStore, SqliteTextRetentionStore>();
        services.AddScoped<MessageHistoryCleanupService>();
        services.AddScoped<TextRetentionService>();
        services.AddSingleton<ChannelSubscriptionRegistry>();
        services.AddHostedService<PresenceBucketCleanupWorker>();
        services.AddSingleton<RealtimeConnectionRegistry>();
        services.AddSingleton<IRealtimeConnectionRegistry>(provider =>
            provider.GetRequiredService<RealtimeConnectionRegistry>());
        services.AddScoped<ChannelPresenceService>();
        services.AddScoped<ChannelPresenceDispatcher>();
        services.AddHostedService<ChannelPresenceWorker>();
        services.AddScoped<ITextEventOutboxStore, SqliteTextEventOutboxStore>();
        services.AddScoped<TextChannelService>();
        services.AddScoped<TextReactionService>();
        services.AddScoped<ITextEventPublisher, SignalRTextEventPublisher>();
        services.AddScoped<TextEventOutboxDispatcher>();
        services.AddHostedService<TextEventOutboxWorker>();
        services.AddHostedService<TextRetentionWorker>();
    }
}
