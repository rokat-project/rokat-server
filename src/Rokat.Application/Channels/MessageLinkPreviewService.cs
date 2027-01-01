using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Rokat.Application.Channels;

/// <summary>Derives previews from current authorized messages and rejects stale image requests after edits.</summary>
public sealed class MessageLinkPreviewService(IChatFeatureStore messages, ILinkPreviewFetcher fetcher)
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().DisableHtml().UseAutoLinks().Build();

    public async Task<MessageLinkPreviewsResponse> ReadAsync(Guid userId, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var message = await messages.GetLinkPreviewMessageAsync(userId, channelId, messageId, cancellationToken);
        var previews = await ReadPreviewsAsync(message, cancellationToken);
        var current = await messages.GetLinkPreviewMessageAsync(userId, channelId, messageId, cancellationToken);
        return new MessageLinkPreviewsResponse(current.Version == message.Version && !current.IsDeleted
            ? previews.Select(x => x.Preview).ToArray()
            : []);
    }

    public async Task<byte[]?> ReadImageAsync(Guid userId, Guid channelId, Guid messageId, int index,
        string? expectedUrl, CancellationToken cancellationToken = default)
    {
        var message = await messages.GetLinkPreviewMessageAsync(userId, channelId, messageId, cancellationToken);
        if (index is < 0 or >= LinkPreviewLimits.MaximumPreviews ||
            string.IsNullOrWhiteSpace(expectedUrl) || expectedUrl.Length > LinkPreviewLimits.MaximumUrlLength)
            return null;
        var previews = await ReadPreviewsAsync(message, cancellationToken);
        if (index >= previews.Length || previews[index].Preview.Url != expectedUrl ||
            previews[index].ImageUrl is not { } imageUrl)
            return null;
        var bytes = await fetcher.FetchImageAsync(imageUrl, cancellationToken);
        var current = await messages.GetLinkPreviewMessageAsync(userId, channelId, messageId, cancellationToken);
        return current.Version == message.Version && !current.IsDeleted ? bytes : null;
    }

    private async Task<PreviewSource[]> ReadPreviewsAsync(LinkPreviewMessageRecord message,
        CancellationToken cancellationToken)
    {
        if (message.IsDeleted || string.IsNullOrWhiteSpace(message.Content)) return [];
        var links = Markdown.Parse(message.Content, Pipeline).Descendants<LinkInline>()
            .Where(x => !x.IsImage)
            .Select(x => ParseUrl(x.Url))
            .OfType<Uri>()
            .DistinctBy(x => x.AbsoluteUri)
            .Take(LinkPreviewLimits.MaximumPreviews)
            .ToArray();
        var results = await Task.WhenAll(links.Select(async url =>
        {
            var metadata = await fetcher.FetchAsync(url, cancellationToken);
            return metadata is null
                ? null
                : new PreviewSource(new LinkPreviewDto(url.AbsoluteUri,
                        metadata.SiteName, metadata.Title, metadata.Description, metadata.ImageUrl is not null),
                    metadata.ImageUrl);
        }));
        return [.. results.OfType<PreviewSource>()];
    }

    private static Uri? ParseUrl(string? value)
    {
        return value is { Length: > 0 and <= LinkPreviewLimits.MaximumUrlLength } &&
               Uri.TryCreate(value, UriKind.Absolute, out var url) &&
               url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.UserInfo) &&
               url.AbsoluteUri.Length <= LinkPreviewLimits.MaximumUrlLength
            ? url
            : null;
    }

    private sealed record PreviewSource(LinkPreviewDto Preview, Uri? ImageUrl);
}
