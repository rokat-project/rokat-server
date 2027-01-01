namespace Rokat.Domain.Channels;

/// <summary>Identifies the persistent channel kind supported by the server.</summary>
public enum ChannelType
{
    Text = 0,
    Voice = 1,
    Category = 2,
    Forum = 3,
    ForumPost = 4
}
