namespace Rokat.Domain.Operations;

/// <summary>Retains the bounded source image separately from settings so ordinary server reads do not load it.</summary>
public sealed class ServerBannerOriginal
{
    private ServerBannerOriginal()
    {
    }

    public ServerBannerOriginal(byte[] content)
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
            throw new ArgumentException("Invalid server image size.", nameof(content));
        Content = content;
    }
}
