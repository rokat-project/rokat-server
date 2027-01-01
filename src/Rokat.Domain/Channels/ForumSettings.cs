namespace Rokat.Domain.Channels;

/// <summary>Owns publication guidance and defaults copied when a new forum topic is created.</summary>
public sealed class ForumSettings
{
    private ForumSettings()
    {
    }

    public ForumSettings(Guid forumId)
    {
        ForumId = forumId != Guid.Empty ? forumId : throw new ArgumentException("A forum is required.");
    }

    public Guid ForumId { get; private set; }
    public string Guidelines { get; private set; } = string.Empty;
    public int DefaultSortOrder { get; private set; }
    public string? DefaultReactionEmoji { get; private set; }
    public int DefaultAutoArchiveMinutes { get; private set; } = 4320;
    public string AvailableTagsJson { get; private set; } = "[]";
    public IReadOnlyList<string> AvailableTags => ForumTags.Read(AvailableTagsJson);
    public long Version { get; private set; } = 1;

    public static void RequireArchiveMinutes(int minutes)
    {
        if (minutes is not (60 or 1440 or 4320 or 10080))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The inactivity interval is invalid.");
    }

    public void Update(string guidelines, int sort, string? emoji, int archiveMinutes, long expectedVersion,
        IReadOnlyList<string>? availableTags = null)
    {
        if (Version != expectedVersion)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "Forum settings have changed.");
        if (guidelines.EnumerateRunes().Count() > 4096 || sort is < 0 or > 3 || emoji?.Length > 160)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "Forum settings are invalid.");
        RequireArchiveMinutes(archiveMinutes);
        var tags = ForumTags.Normalize(availableTags, ForumTags.MaximumAvailableTags);
        Guidelines = guidelines;
        DefaultSortOrder = sort;
        DefaultReactionEmoji = string.IsNullOrWhiteSpace(emoji) ? null : emoji;
        DefaultAutoArchiveMinutes = archiveMinutes;
        AvailableTagsJson = ForumTags.Serialize(tags);
        Version = expectedVersion + 1;
    }
}
