using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Rokat.Contracts.Transport;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

public sealed record BotInstallationOptions(string PublicServerOrigin);
public sealed record BotManifestDownload(string Json, ServerIdentity? Identity);

/// <summary>Fetches bounded public bot resources through a validated, pinned socket.</summary>
public sealed class BotRemoteHttp(BotInstallationOptions options) : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private readonly SemaphoreSlim _concurrency = new(4, 4);
    internal Func<HttpMessageHandler>? ManifestTransport { get; init; }

    public void Dispose() => _concurrency.Dispose();

    internal static BotRuleException IdentityConflict() => new("ServerIdentityMismatch",
        "The bot service identity changed. Verify the service with its operator.");

    internal static Uri RequireUrl(string value)
    {
        if (value is null || value.Length > 4096 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !BotServiceAddressPolicy.IsSupportedEndpoint(uri))
            throw new BotRuleException("BotConfigurationUrlInvalid",
                "Use a public HTTPS or Noise-protected HTTP link.");
        return uri;
    }

    public async Task<BotManifestDownload> FetchManifestAsync(string url, CancellationToken ct,
        ServerIdentity? expected = null)
    {
        var (json, peer) = await SendAsync(url, null, expected, ct);
        return new BotManifestDownload(json, peer);
    }

    public async Task<BotInstallationHandshakeResponse> RequestHandshakeAsync(string url,
        BotInstallationHandshakeRequest request, ServerIdentity? expected, CancellationToken ct)
    {
        var (body, _) = await SendAsync(url, request, expected, ct);
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<BotInstallationHandshakeResponse>(body,
                       BotManifestValidation.Json)
                   ?? throw new BotRuleException("BotConfigurationInvalid",
                       "The installation service returned an empty response.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new BotRuleException("BotConfigurationInvalid",
                "The installation service returned an invalid response.");
        }
    }

    private async Task<(string Body, ServerIdentity? Peer)> SendAsync(string value,
        BotInstallationHandshakeRequest? payload, ServerIdentity? expected, CancellationToken ct)
    {
        if (!ServerAddressPolicy.TryParseExplicitOrigin(options.PublicServerOrigin, out var server) ||
            !await ServerAddressPolicy.IsSupportedHostAsync(server, ct))
            throw new BotRuleException("BotPublicServerOriginRequired", "The Rokat server origin must be public.");
        var uri = RequireUrl(value);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        var acquired = false;
        try
        {
            await _concurrency.WaitAsync(deadline.Token);
            acquired = true;
            ServerIdentity? observed = null;
            var origin = RokatTransport.Origin(uri);
            if (payload is not null && origin.Scheme == "http" && expected is null) throw IdentityConflict();
            void Verify(Uri address, ServerIdentity peer)
            {
                if (address != origin || expected is not null && expected != peer ||
                    observed is not null && observed != peer) throw IdentityConflict();
                observed = peer;
            }

            using var handler = origin.Scheme == "http" ? RokatHttp.CreateHandler(Verify)
                : payload is null && ManifestTransport is not null ? ManifestTransport() : RokatHttp.CreatePublicHandler();
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, uri);
            request.Headers.Accept.ParseAdd("application/json");
            if (payload is not null) request.Content = JsonContent.Create(payload, options: BotManifestValidation.Json);
            using var response =
                await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                if (payload is not null && await IsIdentityConflictAsync(response.Content, deadline.Token))
                    throw IdentityConflict();
                throw new BotRuleException("BotApiVersionUnsupported",
                    "The bot service rejected the negotiated API version.");
            }
            if (!response.IsSuccessStatusCode)
                throw new BotRuleException("BotServiceUnavailable",
                    "The external bot service could not accept the request.");
            if (response.Content.Headers.ContentLength is > 65536 ||
                response.Content.Headers.ContentType?.MediaType is not ("application/json"
                    or "application/manifest+json"))
                throw new BotRuleException("BotConfigurationInvalid",
                    "The configuration must be JSON of at most 64 KiB.");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var block = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(block, deadline.Token)) > 0)
            {
                if (buffer.Length + read > 65536)
                    throw new BotRuleException("BotConfigurationInvalid", "The configuration exceeds 64 KiB.");
                buffer.Write(block, 0, read);
            }

            if (origin.Scheme == "http" && observed is null) throw IdentityConflict();
            return (new UTF8Encoding(false, true).GetString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)), observed);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or DecoderFallbackException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
                if (inner is BotRuleException { Code: "ServerIdentityMismatch" } or
                    RokatTransportException { Code: "ServerIdentityMismatch" }) throw IdentityConflict();
            throw new BotRuleException("BotServiceUnavailable", "The external bot service is unavailable.");
        }
        finally
        {
            if (acquired) _concurrency.Release();
        }
    }

    /// <summary>Accepts only the SDK's bounded identity error. Never relay remote text or exception details.</summary>
    internal static async Task<bool> IsIdentityConflictAsync(HttpContent content, CancellationToken ct)
    {
        const int limit = 1024;
        if (content.Headers.ContentLength is > limit || content.Headers.ContentType?.MediaType != "application/json")
            return false;
        var buffer = new byte[limit + 1];
        await using var stream = await content.ReadAsStreamAsync(ct);
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > limit) return false;
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("code", out var code) &&
                   code.ValueKind == JsonValueKind.String && code.ValueEquals("ServerIdentityMismatch");
        }
        catch (JsonException) { return false; }
    }
}
