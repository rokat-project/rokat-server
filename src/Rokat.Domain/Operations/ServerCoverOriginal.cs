namespace Rokat.Domain.Operations;

/// <summary>Retains the bounded original cover independently of settings for repeatable administrator framing.</summary>
public sealed class ServerCoverOriginal
{
    private ServerCoverOriginal()
    {
    }

    public ServerCoverOriginal(byte[] content)
    {
        Replace(content);
    }

    public int Id { get; private set; } = 1;
    private byte[] _content = [];

    public byte[] Content
    {
        get => [.. _content];
        private set => _content = [.. value];
    }

    public void Replace(byte[] content)
    {
        if (content.Length is 0 or > 8388608)
            throw new ArgumentException("Invalid server cover size.", nameof(content));
        Content = content;
    }
}
