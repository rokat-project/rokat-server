namespace Rokat.Application.Channels;

/// <summary>Fetches bounded public web metadata and sanitized preview images without exposing client credentials.</summary>
public interface ILinkPreviewFetcher
{
    Task<ExternalLinkPreview?> FetchAsync(Uri url, CancellationToken cancellationToken = default);
    Task<byte[]?> FetchImageAsync(Uri url, CancellationToken cancellationToken = default);
}

public sealed record ExternalLinkPreview(
    string? SiteName,
    string? Title,
    string? Description,
    Uri? ImageUrl);
