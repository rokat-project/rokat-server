using System.Text;
using AngleSharp.Html.Parser;
using Rokat.Application.Channels;
using SkiaSharp;

namespace Rokat.Infrastructure.Channels;

/// <summary>Caches bounded public link metadata and renders untrusted image downloads into static JPEG previews.</summary>
public sealed class PublicLinkPreviewFetcher : ILinkPreviewFetcher, IDisposable
{
    private const int MaximumHtmlBytes = 2 * 1024 * 1024;
    private const int MaximumSourceImageBytes = 8 * 1024 * 1024;
    private readonly PublicPreviewWebClient _web = new();
    private readonly SemaphoreSlim _slots = new(4);
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, CacheEntry<ExternalLinkPreview>> _metadata = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CacheEntry<byte[]>> _images = new(StringComparer.Ordinal);

    public Task<ExternalLinkPreview?> FetchAsync(Uri url, CancellationToken cancellationToken = default)
    {
        return CachedAsync(_metadata, 128, url, FetchMetadataCoreAsync, cancellationToken);
    }

    public Task<byte[]?> FetchImageAsync(Uri url, CancellationToken cancellationToken = default)
    {
        return CachedAsync(_images, 32, url, FetchImageCoreAsync, cancellationToken);
    }

    private Task<T?> CachedAsync<T>(Dictionary<string, CacheEntry<T>> cache, int capacity, Uri url,
        Func<Uri, CancellationToken, Task<T?>> load, CancellationToken cancellationToken) where T : class
    {
        if (!PublicPreviewWebClient.IsAllowedUrl(url)) return Task.FromResult<T?>(null);
        var canonical = new UriBuilder(url) { Fragment = string.Empty }.Uri;
        Task<T?> result;
        lock (_cacheLock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in cache.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray())
                cache.Remove(expired);
            if (!cache.TryGetValue(canonical.AbsoluteUri, out var entry))
            {
                if (cache.Count >= capacity)
                {
                    var oldest = cache.Where(x => x.Value.Value.IsCompleted).OrderBy(x => x.Value.ExpiresAt)
                        .FirstOrDefault();
                    if (oldest.Key is null) return Task.FromResult<T?>(null);
                    cache.Remove(oldest.Key);
                }

                entry = new CacheEntry<T> { ExpiresAt = now.AddMinutes(10) };
                cache.Add(canonical.AbsoluteUri, entry);
                entry.Value = LoadAsync(entry, canonical, load);
            }

            result = entry.Value;
        }

        return result.WaitAsync(cancellationToken);
    }

    private async Task<T?> LoadAsync<T>(CacheEntry<T> entry, Uri url,
        Func<Uri, CancellationToken, Task<T?>> load) where T : class
    {
        T? result = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var acquired = false;
        try
        {
            await _slots.WaitAsync(timeout.Token);
            acquired = true;
            result = await load(url, timeout.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A preview is optional. Do not log arbitrary external URLs or remote response bodies.
        }
        finally
        {
            if (acquired) _slots.Release();
            lock (_cacheLock)
            {
                entry.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(result is null ? 1 : 10);
            }
        }

        return result;
    }

    private async Task<ExternalLinkPreview?> FetchMetadataCoreAsync(Uri url, CancellationToken cancellationToken)
    {
        var content = await _web.ReadAsync(url, MaximumHtmlBytes, false, cancellationToken);
        if (content is null) return null;
        if (content.ContentType.StartsWith("image/", StringComparison.Ordinal))
            return new ExternalLinkPreview(Limit(content.Url.IdnHost, LinkPreviewLimits.MaximumSiteNameLength),
                null, null, content.Url);
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(content.Charset))
            try
            {
                encoding = Encoding.GetEncoding(content.Charset.Trim('"', '\''));
            }
            catch (ArgumentException)
            {
            }

        using var document = await new HtmlParser(new HtmlParserOptions { IsScripting = false })
            .ParseDocumentAsync(encoding.GetString(content.Bytes), cancellationToken);
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in document.QuerySelectorAll("meta[content]"))
        {
            var name = element.GetAttribute("property") ?? element.GetAttribute("name");
            var value = element.GetAttribute("content");
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                metadata.TryAdd(name, value);
        }

        var siteName = Limit(Meta("og:site_name") ?? content.Url.IdnHost, LinkPreviewLimits.MaximumSiteNameLength);
        var title = Limit(Meta("og:title", "twitter:title") ?? document.Title, LinkPreviewLimits.MaximumTitleLength);
        var description = Limit(Meta("og:description", "twitter:description", "description"),
            LinkPreviewLimits.MaximumDescriptionLength);
        var imageValue = Meta("og:image:secure_url", "og:image", "og:image:url", "twitter:image", "twitter:image:src");
        Uri? imageUrl = null;
        if (imageValue is { Length: <= LinkPreviewLimits.MaximumUrlLength } &&
            Uri.TryCreate(content.Url, imageValue.Trim(), out var candidate) &&
            PublicPreviewWebClient.IsAllowedUrl(candidate))
            imageUrl = candidate;
        return title is null && description is null && imageUrl is null
            ? null
            : new ExternalLinkPreview(siteName, title, description, imageUrl);

        string? Meta(params string[] names)
        {
            return names.Select(metadata.GetValueOrDefault)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        }
    }

    private async Task<byte[]?> FetchImageCoreAsync(Uri url, CancellationToken cancellationToken)
    {
        var content = await _web.ReadAsync(url, MaximumSourceImageBytes, true, cancellationToken);
        if (content is null) return null;
        cancellationToken.ThrowIfCancellationRequested();
        using var data = SKData.CreateCopy(content.Bytes);
        using var codec = SKCodec.Create(data);
        if (codec is not
            {
                EncodedFormat: SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or
                SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif
            }) return null;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 16_000_000) return null;
        var decoded = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var original = new SKBitmap(decoded);
        if (codec.GetPixels(decoded, original.GetPixels()) != SKCodecResult.Success) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var scale = Math.Min(1d, Math.Min(1200d / info.Width, 800d / info.Height));
        using var output =
            new SKBitmap(Math.Max(1, (int)(info.Width * scale)), Math.Max(1, (int)(info.Height * scale)));
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.White);
        using var source = SKImage.FromBitmap(original);
        canvas.DrawImage(source, SKRect.Create(output.Width, output.Height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        using var image = SKImage.FromBitmap(output);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        cancellationToken.ThrowIfCancellationRequested();
        return jpeg is not null && jpeg.Size <= LinkPreviewLimits.MaximumImageBytes ? jpeg.ToArray() : null;
    }

    private static string? Limit(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = new StringBuilder(Math.Min(value.Length, maximumLength));
        var space = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                space = result.Length > 0;
                continue;
            }

            if (space && result.Length < maximumLength) result.Append(' ');
            space = false;
            if (result.Length == maximumLength) break;
            result.Append(character);
        }

        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result.Length--;
        return result.Length == 0 ? null : result.ToString().TrimEnd();
    }

    public void Dispose()
    {
        _web.Dispose();
        _slots.Dispose();
    }

    /// <summary>Shares one in-flight fetch and records its bounded success or negative cache lifetime.</summary>
    private sealed class CacheEntry<T> where T : class
    {
        public DateTimeOffset ExpiresAt { get; set; }
        public Task<T?> Value { get; set; } = Task.FromResult<T?>(null);
    }
}
