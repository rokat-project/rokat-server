namespace Rokat.Application.Channels;

/// <summary>Configures the owner-selected server-wide resource budget for active forum topics.</summary>
public sealed class ForumLimits
{
    private int _maximumActivePosts = 1000;

    public int MaximumActivePosts
    {
        get => Volatile.Read(ref _maximumActivePosts);
        set => Volatile.Write(ref _maximumActivePosts, value);
    }

    public void Validate()
    {
        if (MaximumActivePosts < 1) throw new ArgumentOutOfRangeException(nameof(MaximumActivePosts));
    }
}
