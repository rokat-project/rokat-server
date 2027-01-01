namespace Rokat.Domain.Channels;

/// <summary>Provides the durable singleton lock that serializes activation quota decisions across different forums.</summary>
public sealed class ForumQuotaState
{
    public int Id { get; private set; } = 1;
    public long Revision { get; private set; } = 1;
}
