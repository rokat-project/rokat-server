namespace Rokat.Domain.Channels;

/// <summary>Owns a forum topic's authorship, independent archive and lock state, and accepted-publication activity.</summary>
public sealed class ForumPost
{
    private ForumPost()
    {
    }

    public ForumPost(Guid id, Guid forumId, Guid authorId, string title, Guid firstMessageId,
        int autoArchiveMinutes, DateTimeOffset now, IReadOnlyList<string>? tags = null)
    {
        if (id == Guid.Empty || forumId == Guid.Empty || authorId == Guid.Empty || firstMessageId == Guid.Empty)
            throw new ArgumentException("Topic identities are required.");
        Id = id;
        ForumId = forumId;
        AuthorId = authorId;
        FirstMessageId = firstMessageId;
        Title = ValidateTitle(title);
        var normalizedTags = ForumTags.Normalize(tags, ForumTags.MaximumPostTags);
        ForumSettings.RequireArchiveMinutes(autoArchiveMinutes);
        AutoArchiveMinutes = autoArchiveMinutes;
        CreatedAt = LastActivityAt = now.ToUniversalTime();
        AutoArchiveAt = LastActivityAt.AddMinutes(autoArchiveMinutes);
        TagsJson = ForumTags.Serialize(normalizedTags);
        TagsSearchIndex = ForumTags.SearchIndex(normalizedTags);
    }

    public Guid Id { get; private set; }
    public Guid ForumId { get; private set; }
    public Guid AuthorId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public Guid FirstMessageId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset LastActivityAt { get; private set; }
    public DateTimeOffset AutoArchiveAt { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    public bool Locked { get; private set; }
    public bool IsPinned { get; private set; }
    public int AutoArchiveMinutes { get; private set; }
    public int ViewCount { get; private set; }
    public Guid? ThumbnailAttachmentId { get; private set; }
    public string TagsJson { get; private set; } = "[]";
    public string TagsSearchIndex { get; private set; } = string.Empty;
    public IReadOnlyList<string> Tags => ForumTags.Read(TagsJson);
    public long Version { get; private set; } = 1;

    /// <summary>Archived topics are read-only until explicitly restored. Moderators may reply in locked, active topics.</summary>
    public bool AllowsReplyFrom(ChannelPermission permissions)
    {
        return ArchivedAt is null &&
               (!Locked || (permissions & ChannelPermission.ManageForumPosts) == ChannelPermission.ManageForumPosts);
    }

    public static string ValidateTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "A topic title is required.");
        title = title.Trim();
        if (title.EnumerateRunes().Count() is < 1 or > 100 || title.Any(char.IsControl))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "A single-line title of 1–100 characters is required.");
        return title;
    }

    public void RequireVersion(long version)
    {
        if (version != Version) throw new ChannelRuleException(ChannelRuleFailure.Conflict, "The topic has changed.");
    }

    public void RequireManage(Guid actor, bool moderator)
    {
        if (!moderator && (actor != AuthorId || Locked))
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "The topic operation is not permitted.");
    }

    /// <summary>Checks edit access before submitted content can trigger moderation.</summary>
    public void RequireEdit(Guid actor, bool moderator, long expectedVersion)
    {
        RequireManage(actor, moderator);
        if (ArchivedAt is not null)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Restore the topic before editing it.");
        RequireVersion(expectedVersion);
    }

    public void Update(Guid actor, bool moderator, string title, Guid? thumbnail, long expectedVersion,
        IReadOnlyList<string>? tags = null)
    {
        RequireEdit(actor, moderator, expectedVersion);
        var valid = ValidateTitle(title);
        var normalizedTags = ForumTags.Normalize(tags, ForumTags.MaximumPostTags);
        Title = valid;
        ThumbnailAttachmentId = thumbnail;
        TagsJson = ForumTags.Serialize(normalizedTags);
        TagsSearchIndex = ForumTags.SearchIndex(normalizedTags);
        Version++;
    }

    /// <summary>Applies the administrator's forum-wide inactivity interval without changing topic activity.</summary>
    public void ApplyArchiveInterval(int minutes)
    {
        ForumSettings.RequireArchiveMinutes(minutes);
        if (AutoArchiveMinutes == minutes) return;
        AutoArchiveAt = AutoArchiveAt.AddMinutes(minutes - AutoArchiveMinutes);
        AutoArchiveMinutes = minutes;
        Version++;
    }

    /// <summary>Counts a profile's first authorized topic opening after its unique view has been reserved.</summary>
    public void RecordView()
    {
        ViewCount = checked(ViewCount + 1);
    }

    public void ChangeState(Guid actor, bool moderator, int action, DateTimeOffset now, long expectedVersion)
    {
        RequireVersion(expectedVersion);
        if (ArchivedAt is not null && action is not (2 or 5))
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Restore the topic first.");
        switch (action)
        {
            case 1 or 3 or 4 when !moderator:
                throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Moderation rights are required.");
            case 0 or 2 or 5:
                RequireManage(actor, moderator);
                break;
        }
        switch (action)
        {
            case 0:
                ArchivedAt = now.ToUniversalTime();
                IsPinned = false;
                break;
            case 1:
                ArchivedAt = now.ToUniversalTime();
                Locked = true;
                IsPinned = false;
                break;
            case 2:
                if (!Locked)
                    throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Only a closed topic can be opened.");
                ArchivedAt = null;
                Locked = false;
                AutoArchiveAt = now.ToUniversalTime().AddMinutes(AutoArchiveMinutes);
                break;
            case 5:
                if (ArchivedAt is null || Locked)
                    throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                        "Only an unlocked archive can be restored.");
                ArchivedAt = null;
                AutoArchiveAt = now.ToUniversalTime().AddMinutes(AutoArchiveMinutes);
                break;
            case 3:
                IsPinned = true;
                break;
            case 4: IsPinned = false; break;
            default: throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The topic action is invalid.");
        }

        Version++;
    }

    public void RecordPublication(DateTimeOffset now)
    {
        if (ArchivedAt is not null)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Restore the topic before publishing.");
        LastActivityAt = now.ToUniversalTime();
        AutoArchiveAt = LastActivityAt.AddMinutes(AutoArchiveMinutes);
        Version++;
    }

    public void AutoArchive(DateTimeOffset now)
    {
        if (ArchivedAt is not null || IsPinned || AutoArchiveAt > now) return;
        ArchivedAt = now.ToUniversalTime();
        Version++;
    }

    public void Unpin()
    {
        if (!IsPinned) return;

        IsPinned = false;
        Version++;
    }
}
