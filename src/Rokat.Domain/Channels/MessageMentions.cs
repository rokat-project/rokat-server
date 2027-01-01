namespace Rokat.Domain.Channels;

/// <summary>Identifies an unambiguous direct mention in UTF-16 coordinates of the stored text.</summary>
public readonly record struct MessageProfileMention(int Offset, int Length, Guid ProfileId);

/// <summary>Snapshots authorized recipients and direct profile references for one version of a message.</summary>
public sealed record MessageMentions(IReadOnlyList<Guid> Recipients, IReadOnlyList<MessageProfileMention> Profiles)
{
    public static MessageMentions Empty { get; } = new([], []);
}
