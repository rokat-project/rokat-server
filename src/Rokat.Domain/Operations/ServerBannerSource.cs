namespace Rokat.Domain.Operations;

public sealed record ServerBannerSource(byte[] Content, double X, double Y, double Scale)
{
    public string PublishedContentType { get; init; } = "image/jpeg";
}
