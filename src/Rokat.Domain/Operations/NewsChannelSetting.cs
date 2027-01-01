namespace Rokat.Domain.Operations;

/// <summary>Identifies the current channel election for automatic server news.</summary>
public sealed class NewsChannelSetting(Guid? channelId)
{
    private NewsChannelSetting() : this(null)
    {
    }

    public int Id { get; private set; } = 1;
    public Guid? ChannelId { get; private set; } = channelId;
    public Guid SelectionId { get; private set; } = Guid.NewGuid();

    public void Select(Guid? value)
    {
        if (ChannelId == value) return;
        ChannelId = value;
        SelectionId = Guid.NewGuid();
    }
}
