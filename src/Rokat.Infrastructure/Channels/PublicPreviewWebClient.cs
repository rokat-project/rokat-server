using System.Net;
using System.Net.Sockets;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Rokat.Infrastructure.Channels;

/// <summary>Reads bounded public HTTP resources with DNS-pinned connections and validation of every redirect.</summary>
internal sealed class PublicPreviewWebClient : IDisposable
{
    private static readonly ResiliencePipeline<PublicPreviewContent?> Reads =
        new ResiliencePipelineBuilder<PublicPreviewContent?>()
            .AddTimeout(TimeSpan.FromSeconds(8))
            .AddRetry(new RetryStrategyOptions<PublicPreviewContent?>
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromMilliseconds(100),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = arguments => new ValueTask<bool>(
                    arguments.Outcome.Exception is not NonPublicPreviewAddressException &&
                    arguments.Outcome.Exception is HttpRequestException or IOException),
                DelayGenerator = arguments => new ValueTask<TimeSpan?>(
                    (arguments.Outcome.Exception as TransientPreviewResponseException)?.RetryDelay)
            })
            .Build();

    private readonly HttpClient _http;

    internal PublicPreviewWebClient(HttpMessageHandler? innerHandler = null)
    {
        _http = new HttpClient(innerHandler ?? CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static SocketsHttpHandler CreateHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression =
                DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 4,
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 1024,
            ResponseDrainTimeout = TimeSpan.FromSeconds(1),
            ConnectCallback = ConnectAsync
        };
    }

    public async Task<PublicPreviewContent?> ReadAsync(Uri url, int maximumBytes, bool image,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Reads.ExecuteAsync(
                static (state, token) => state.Client.ReadAttemptAsync(state.Url, state.MaximumBytes, state.Image, token),
                (Client: this, Url: url, MaximumBytes: maximumBytes, Image: image), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutRejectedException exception)
        {
            throw new OperationCanceledException("The public preview read timed out.", exception, cancellationToken);
        }
    }

    private async ValueTask<PublicPreviewContent?> ReadAttemptAsync(Uri url, int maximumBytes, bool image,
        CancellationToken cancellationToken)
    {
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            if (!IsAllowedUrl(url)) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Rokat-LinkPreview/1.0");
            request.Headers.Accept.ParseAdd(image
                ? "image/jpeg, image/png, image/webp, image/gif"
                : "text/html, application/xhtml+xml, image/jpeg;q=0.8, image/png;q=0.8, image/webp;q=0.8");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirect == 3 || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(url, location, out var target)) return null;
                url = target;
                continue;
            }

            if (IsTransient(response.StatusCode))
                throw new TransientPreviewResponseException(RetryAfter(response));
            if (!response.IsSuccessStatusCode) return null;
            var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            var isImage = contentType is "image/jpeg" or "image/png" or "image/webp" or "image/gif";
            if (!image && isImage)
                return new PublicPreviewContent(url, contentType!, null, []);
            if (image ? !isImage : contentType is not ("text/html" or "application/xhtml+xml")) return null;
            if (response.Content.Headers.ContentLength > maximumBytes) return null;
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var count = await input.ReadAsync(buffer, cancellationToken);
                if (count == 0) break;
                if (output.Length + count > maximumBytes) return null;
                output.Write(buffer, 0, count);
            }

            return output.Length == 0
                ? null
                : new PublicPreviewContent(url, contentType!,
                    response.Content.Headers.ContentType?.CharSet,
                    output.Length == output.Capacity ? output.GetBuffer() : output.ToArray());
        }

        return null;
    }

    internal static bool IsAllowedUrl(Uri url)
    {
        return url is
        {
            IsAbsoluteUri: true, Scheme: "http" or "https", AbsoluteUri.Length: <= LinkPreviewLimits.MaximumUrlLength
        } && string.IsNullOrEmpty(url.UserInfo) &&
               !string.IsNullOrWhiteSpace(url.Host) &&
               (!IPAddress.TryParse(url.DnsSafeHost, out var address) ||
                ServerAddressPolicy.IsSupportedAddress(address));
    }

    private static bool IsTransient(HttpStatusCode status)
    {
        return status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date is { } date
            ? date - (response.Headers.Date ?? DateTimeOffset.UtcNow)
            : null);
        return delay is { } value
            ? TimeSpan.FromMilliseconds(Math.Clamp(value.TotalMilliseconds, 0, 86_400_000))
            : null;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        // Reject mixed public/private answers rather than allowing the operating system to choose a private address.
        if (!ServerAddressPolicy.AreSupportedAddresses(addresses))
            throw new NonPublicPreviewAddressException();
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Link preview target could not be reached.");
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    /// <summary>Stops retries when DNS resolves a preview target to a forbidden network.</summary>
    private sealed class NonPublicPreviewAddressException() : HttpRequestException(
        "Link preview target is not a public address.");

    /// <summary>Carries only the retry delay of a transient response without retaining a URL or response body.</summary>
    private sealed class TransientPreviewResponseException(TimeSpan? retryAfter) : HttpRequestException(
        "The public preview service is temporarily unavailable.")
    {
        internal TimeSpan? RetryDelay { get; } = retryAfter;
    }
}

internal sealed record PublicPreviewContent(Uri Url, string ContentType, string? Charset, byte[] Bytes);
