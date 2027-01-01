namespace Rokat.Domain.Channels;

/// <summary>Represents an ordered text or voice channel and its monotonic cursors.</summary>
public sealed class Channel
{
    private Channel()
    {
    }

    public Channel(Guid id, ChannelType type, string name, int position = 0, Channel? parent = null,
        string? iconKey = null, int? maxParticipants = null, int microphoneBitrateKbps = 64)
    {
        if (id == Guid.Empty) throw new ArgumentException("Channel identity is required.", nameof(id));
        if (type is not (ChannelType.Text or ChannelType.Voice or ChannelType.Category or ChannelType.Forum
            or ChannelType.ForumPost))
            throw new ArgumentOutOfRangeException(nameof(type));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128 && type != ChannelType.ForumPost) throw new ArgumentOutOfRangeException(nameof(name));
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ValidateIconKey(iconKey);
        if (parent?.Id == id || (type == ChannelType.Category && parent is not null))
            throw new ArgumentException("Categories must be root channels.", nameof(parent));
        if (type == ChannelType.ForumPost)
        {
            if (parent is null || parent.Type != ChannelType.Forum || parent.IsArchived)
                throw new ArgumentException("A forum post requires an active parent forum.", nameof(parent));
        }
        else
        {
            parent?.RequireActiveCategory();
        }

        if (type == ChannelType.Voice)
        {
            ValidateVoiceSettings(maxParticipants, microphoneBitrateKbps);
            MaxParticipants = maxParticipants;
            MicrophoneBitrateKbps = microphoneBitrateKbps;
        }
        else if (maxParticipants.HasValue || microphoneBitrateKbps != 64)
            throw new ArgumentException("Only voice channels have voice settings.");

        Id = id;
        Type = type;
        Name = name;
        Position = position;
        ParentId = parent?.Id;
        IconKey = iconKey;
    }

    public Guid Id { get; private set; }
    public ChannelType Type { get; private set; }
    public Guid? ParentId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? IconKey { get; private set; }
    public int Position { get; private set; }
    public int? MaxParticipants { get; private set; }
    public int MicrophoneBitrateKbps { get; private set; } = 64;
    public DateTimeOffset? ArchivedAt { get; private set; }
    public long MessageSequence { get; private set; }
    public long EventSequence { get; private set; }
    public long Version { get; private set; } = 1;

    public bool IsArchived => ArchivedAt.HasValue;
    public bool IsAfk { get; private set; }
    public Guid? TemporaryOwnerId { get; private set; }
    public bool IsTemporary => TemporaryOwnerId.HasValue;

    public bool AcceptsText => Type is ChannelType.Text or ChannelType.ForumPost || IsTemporary;

    /// <summary>Rejects text mutations independently of the transport invoking the channel.</summary>
    public void RequireTextAvailable(bool writable)
    {
        if (!AcceptsText)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "The channel does not accept text messages.");
        if (writable && IsArchived)
            throw new ChannelRuleException(ChannelRuleFailure.ArchivedChannel, "The channel is archived.");
    }

    /// <summary>Changes the user-managed structure only after all proposed values and parent facts are valid.</summary>
    public void UpdateDetails(string name, int position, Channel? parent, bool updateIcon = false,
        string? iconKey = null)
    {
        if (Type == ChannelType.ForumPost)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Use forum commands to change a post.");
        if (IsAfk)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                "Use administrator AFK settings for this room.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128) throw new ArgumentOutOfRangeException(nameof(name));
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        if (parent is not null)
        {
            if (IsTemporary)
                throw new ChannelRuleException(ChannelRuleFailure.Conflict,
                    "Temporary rooms belong to their own section.");
            if (Type == ChannelType.Category)
                throw new ChannelRuleException(ChannelRuleFailure.Conflict, "Categories must be at the root.");
            if (parent.Id == Id)
                throw new ChannelRuleException(ChannelRuleFailure.Conflict, "A channel cannot be its own parent.");
            parent.RequireActiveCategory();
        }

        if (updateIcon) ValidateIconKey(iconKey);
        if (Name == name && Position == position && ParentId == parent?.Id &&
            (!updateIcon || IconKey == iconKey)) return;
        Name = name;
        Position = position;
        ParentId = parent?.Id;
        if (updateIcon) IconKey = iconKey;
        Version++;
    }

    /// <summary>Rejects icon identifiers outside the stable ASCII key format.</summary>
    private static void ValidateIconKey(string? iconKey)
    {
        if (iconKey is null) return;
        if (iconKey.Length is < 1 or > 64 || !IsAsciiLetter(iconKey[0]))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest, "The channel icon key is invalid.");
        for (var index = 1; index < iconKey.Length; index++)
        {
            var character = iconKey[index];
            if (!IsAsciiLetter(character) && character is not (>= '0' and <= '9'))
                throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest,
                    "The channel icon key is invalid.");
        }
    }

    private static bool IsAsciiLetter(char character) => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    public void RequireActiveCategory()
    {
        if (Type != ChannelType.Category || IsArchived)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "The target category is not active.");
    }

    public void RequireStartTextChannel()
    {
        if (Type != ChannelType.Text)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidChannelType,
                "The start channel must be a text channel.");
        if (IsArchived)
            throw new ChannelRuleException(ChannelRuleFailure.ArchivedChannel, "The start channel is archived.");
    }

    /// <summary>Applies a user archive command against the child-existence fact loaded in the same transaction.</summary>
    public void ChangeArchive(bool archived, bool hasChildren, DateTimeOffset at)
    {
        if (Type == ChannelType.ForumPost)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Use forum commands to change a post.");
        if (IsAfk)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                "Use administrator AFK settings for this room.");
        if (IsTemporary)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                "Temporary rooms are deleted instead of archived.");
        if (!archived)
        {
            Restore();
            return;
        }

        if (Type == ChannelType.Category && hasChildren)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "A category with children cannot be archived.");
        ArchiveCore(at);
    }

    /// <summary>Gives one profile management of a voice room that expires with its last participant.</summary>
    public void MarkAsTemporary(Guid ownerId)
    {
        if (Type != ChannelType.Voice || IsAfk || ownerId == Guid.Empty || ParentId.HasValue)
            throw new InvalidOperationException("A temporary room requires an owner and a root voice channel.");
        TemporaryOwnerId = ownerId;
    }

    /// <summary>Marks a server-managed silent room independently of its editable name.</summary>
    public void MarkAsAfk()
    {
        if (Type != ChannelType.Voice || IsTemporary)
            throw new InvalidOperationException("AFK requires a permanent voice channel.");
        IsAfk = true;
    }

    /// <summary>Changes voice capacity without revoking the participants already admitted to the room.</summary>
    public void SetMaxParticipants(int? maxParticipants)
    {
        ConfigureVoiceSettings(maxParticipants, MicrophoneBitrateKbps);
    }

    /// <summary>Changes capacity and microphone quality atomically after validating the complete proposed settings.</summary>
    public void ConfigureVoiceSettings(int? maxParticipants, int bitrateKbps)
    {
        if (Type != ChannelType.Voice)
            throw new InvalidOperationException("Only voice channels have voice settings.");
        ValidateVoiceSettings(maxParticipants, bitrateKbps);
        var changes = (MaxParticipants != maxParticipants ? 1 : 0) + (MicrophoneBitrateKbps != bitrateKbps ? 1 : 0);
        var nextVersion = checked(Version + changes);
        MaxParticipants = maxParticipants;
        MicrophoneBitrateKbps = bitrateKbps;
        Version = nextVersion;
    }

    private static void ValidateVoiceSettings(int? maxParticipants, int bitrateKbps)
    {
        if (maxParticipants is <= 0) throw new ArgumentOutOfRangeException(nameof(maxParticipants));
        if (bitrateKbps is not (32 or 64 or 96 or 128 or 192 or 256))
            throw new ArgumentOutOfRangeException(nameof(bitrateKbps));
    }

    /// <summary>Restores an archived channel or category.</summary>
    public void Restore()
    {
        if (!ArchivedAt.HasValue) return;
        ArchivedAt = null;
        Version++;
    }

    /// <summary>Changes the display name and increments the optimistic version.</summary>
    public void Rename(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128 && Type != ChannelType.ForumPost) throw new ArgumentOutOfRangeException(nameof(name));
        if (Name == name) return;
        Name = name;
        Version++;
    }

    /// <summary>Reserves the next message sequence in the transaction creating the message.</summary>
    public long AdvanceMessageSequence()
    {
        if (MessageSequence == long.MaxValue)
            throw new InvalidOperationException("The channel message sequence is exhausted.");
        return ++MessageSequence;
    }

    /// <summary>Advances the settings revision only for structural and permission events.</summary>
    public long AdvanceStructuralEventSequence()
    {
        var sequence = AdvanceEventSequence();
        Version++;
        return sequence;
    }

    /// <summary>Reserves an event cursor after verifying that a preceding mutation advanced the supplied version.</summary>
    public long ReserveEventSequenceAfterVersionChange(long previousVersion)
    {
        return Version != checked(previousVersion + 1)
            ? throw new InvalidOperationException("The channel version must advance once before reserving this event.")
            : AdvanceEventSequence();
    }

    /// <summary>Orders activity in this channel independently of edits to its settings.</summary>
    public long AdvanceEventSequence()
    {
        if (EventSequence == long.MaxValue)
            throw new InvalidOperationException("The channel event sequence is exhausted.");
        return ++EventSequence;
    }

    /// <summary>Archives the channel while retaining its history and identity.</summary>
    public void Archive(DateTimeOffset at)
    {
        if (Type == ChannelType.Category)
            throw new InvalidOperationException("A category must be archived with its child-existence fact.");
        ArchiveCore(at);
    }

    private void ArchiveCore(DateTimeOffset at)
    {
        if (ArchivedAt.HasValue) return;
        ArchivedAt = at.ToUniversalTime();
        Version++;
    }
}
