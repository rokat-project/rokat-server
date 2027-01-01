using Rokat.Domain.Moderation;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Maps rule values directly while preserving nullable validation inputs and independent list ownership.</summary>
internal static class AutoModMapping
{
    internal static AutoModDefinition ToDomain(AutoModRuleWriteRequest request)
    {
        return new AutoModDefinition(
            request.Name, (Rokat.Domain.Moderation.AutoModTrigger)request.Trigger,
            request.Keywords?.ToArray()!, request.RegexPatterns?.ToArray()!, request.AllowList?.ToArray()!,
            request.ExemptRoleIds?.ToArray()!, request.ExemptChannelIds?.ToArray()!,
            request.Actions?.Select(action => action is null
                ? null!
                : new AutoModAction(
                    (Rokat.Domain.Moderation.AutoModActionKind)action.Kind, action.PublicExplanation,
                    action.AlertChannelId, action.TimeoutSeconds)).ToArray()!,
            request.Spam is { } spam
                ? new AutoModSpamOptions(spam.RepeatedText, spam.RepeatedTextCount, spam.RepeatedTextWindowSeconds,
                    spam.Frequency, spam.FrequencyCount, spam.FrequencyWindowSeconds, spam.CrossChannel,
                    spam.CrossChannelCount, spam.CrossChannelWindowSeconds, spam.RepeatedCharacters,
                    spam.RepeatedCharactersCount, spam.Links, spam.LinkLimit)
                : null,
            request.Mentions is { } mentions
                ? new AutoModMentionOptions(mentions.MentionLimit, mentions.BlockAll, mentions.DetectSeries,
                    mentions.SeriesLimit, mentions.SeriesWindowSeconds)
                : null);
    }

    internal static AutoModActionDto ToContract(AutoModAction action)
    {
        return new AutoModActionDto(
            (Rokat.Contracts.Channels.AutoModActionKind)action.Kind, action.PublicExplanation, action.AlertChannelId,
            action.TimeoutSeconds);
    }

    internal static AutoModSpamOptionsDto? ToContract(AutoModSpamOptions? spam)
    {
        return spam is null
            ? null
            : new AutoModSpamOptionsDto(
                spam.RepeatedText, spam.RepeatedTextCount, spam.RepeatedTextWindowSeconds,
                spam.Frequency, spam.FrequencyCount, spam.FrequencyWindowSeconds, spam.CrossChannel,
                spam.CrossChannelCount, spam.CrossChannelWindowSeconds, spam.RepeatedCharacters,
                spam.RepeatedCharactersCount, spam.Links, spam.LinkLimit);
    }

    internal static AutoModMentionOptionsDto? ToContract(AutoModMentionOptions? mentions)
    {
        return mentions is null
            ? null
            : new AutoModMentionOptionsDto(
                mentions.MentionLimit, mentions.BlockAll, mentions.DetectSeries, mentions.SeriesLimit,
                mentions.SeriesWindowSeconds);
    }
}
