using System.Text.RegularExpressions;

namespace Rokat.Domain.Channels;

/// <summary>Owns an emoji's stable identity and image, versioned name and deletion state.</summary>
public sealed partial class ServerEmoji
{
    private ServerEmoji()
    {
    }

    public ServerEmoji(Guid id, Guid fileId, Guid actorId, string name, string contentType, long size,
        int width, int height, bool animated, string fingerprint)
    {
        ValidateName(name);
        if (id == Guid.Empty || fileId == Guid.Empty || actorId == Guid.Empty || size is <= 0 or > 262144 ||
            width is <= 0 or > 128 || height is <= 0 or > 128)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest,
                "Server emoji dimensions or size are invalid.");
        Id = id;
        FileId = fileId;
        AddedBy = actorId;
        Name = name;
        ActiveName = name.ToUpperInvariant();
        ContentType = contentType;
        Size = size;
        Width = width;
        Height = height;
        IsAnimated = animated;
        Fingerprint = fingerprint;
    }

    public Guid Id { get; private set; }
    public Guid? FileId { get; private set; }
    public Guid AddedBy { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? ActiveName { get; private set; }
    public string ContentType { get; private set; } = string.Empty;
    public long Size { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsAnimated { get; private set; }
    public string Fingerprint { get; private set; } = string.Empty;
    public long Version { get; private set; } = 1;
    public DateTimeOffset? DeletedAt { get; private set; }

    [GeneratedRegex(@"\A[A-Za-z0-9_]{2,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    public static void ValidateName(string name)
    {
        if (name is null || !NameRegex().IsMatch(name))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest,
                "Emoji names require 2–32 letters, digits or underscores.");
    }

    public void Delete(long expectedVersion, DateTimeOffset at)
    {
        if (DeletedAt.HasValue) return;
        if (Version != expectedVersion)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "The emoji has changed.");
        DeletedAt = at.ToUniversalTime();
        ActiveName = null;
        Version++;
    }

    public void Rename(string name, long expectedVersion)
    {
        ValidateName(name);
        if (DeletedAt.HasValue || Version != expectedVersion)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "The emoji has changed.");
        if (Name == name) return;
        Name = name;
        ActiveName = name.ToUpperInvariant();
        Version++;
    }
}
