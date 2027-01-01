using Rokat.Application.Channels;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Bots;

/// <summary>Applies explicit bot notification targets within the installation or webhook permission ceiling.</summary>
internal static class BotMentionResolver
{
    internal static MessageMentionAllowance Validate(BotAllowedMentionsDto? mentions, bool allowMass,
        bool enabled = true)
    {
        MessageMentionAllowance allowance;
        try
        {
            allowance = new MessageMentionAllowance(mentions?.UserIds, mentions?.RoleIds, mentions?.Everyone ?? false);
        }
        catch (ArgumentException)
        {
            throw new BotRuleException("BotContentInvalid", "The allowed mention targets are invalid.");
        }

        if ((!enabled && allowance.HasTargets) || (!allowMass && allowance.HasMassTargets))
            throw new BotRuleException("BotPermissionNotGranted",
                "The requested mentions exceed the current permission.");
        return allowance;
    }

    internal static Task<MessageMentions> ResolveAsync(RokatDbContext database,
        IChannelAuthorizationStore authorization,
        Guid channelId, string text, BotAllowedMentionsDto? mentions, bool allowMass,
        bool enabled, CancellationToken ct)
    {
        var allowance = Validate(mentions, allowMass, enabled);
        if (!allowance.HasTargets) return Task.FromResult(MessageMentions.Empty);
        return new SqliteMessageMentionResolver(database, authorization).ResolveAsync(channelId, text, ct, allowMass,
            allowance);
    }
}
