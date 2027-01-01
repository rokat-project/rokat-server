using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Configuration;
using Rokat.Server.Media.Sfu;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.DirectMessages;

/// <summary>Maps direct-message key directory, encrypted queue, acknowledgement and block operations to HTTP.</summary>
public static class DirectMessageEndpoints
{
    // Base64 '+' must stay compact even when a full page consists of maximum-sized opaque envelopes.
    private static readonly JsonSerializerOptions EnvelopePageJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Lock NotificationLogGate = new();

    // Waker notices are best-effort: clients recover through polling. A stalled SignalR receiver
    // must not hold the already committed HTTP response until the request budget expires.
    private static readonly TimeSpan NotificationTimeout = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<string, (long NextLogAt, long Suppressed)> NotificationFailures =
        new(StringComparer.Ordinal);

    public static void MapDirectMessageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var directMessages = endpoints.MapGroup("/api/v1/direct-messages")
            .AddEndpointFilter<DirectMessageRequestBudgetFilter>();
        directMessages.MapGet("/capabilities", CapabilitiesAsync);
        directMessages.MapPut("/keys", PublishKeysAsync);
        directMessages.MapGet("/peers/{peerId:guid}", PeerAsync);
        directMessages.MapPut("/peers/{peerId:guid}/block", BlockAsync);
        directMessages.MapPost("/peers/{peerId:guid}/claim", ClaimPreKeyAsync);
        directMessages.MapPost("/envelopes", SendAsync);
        directMessages.MapGet("/envelopes", ReadPendingAsync);
        directMessages.MapPut("/envelopes/{senderId:guid}/{envelopeId:guid}/ack", AcknowledgeAsync);
        directMessages.MapGet("/receipts/{envelopeId:guid}", ReceiptAsync);
    }

    private static IResult CapabilitiesAsync(HttpContext context, DirectMessageNetworkOptions network,
        RokatOptions settings, SfuIceServers sfuIce)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        var publicHost = new Uri(settings.PublicServerUrl).Host;
        var stunHost = network.StunHost;
        var stunUrl = network.StunPort == 0
            ? null
            : $"stun://{AuthorityHost(stunHost, publicHost)}:{network.StunPort}";
        var turnServer = network.TurnUdpPort > 0 ? FileRelay(context, network, sfuIce, publicHost) : null;
        return Results.Ok(new DirectMessageCapabilityDto(stunUrl, turnServer));
    }

    private static DirectMessageTurnServerDto FileRelay(HttpContext context, DirectMessageNetworkOptions network,
        SfuIceServers sfuIce, string publicHost)
    {
        var host = AuthorityHost(network.TurnHost, publicHost);
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        var (username, credential) = sfuIce.CreateFileRelayCredential(principal.UserId);
        var relayPorts = network.ParseTurnRelayPortRange();
        return new DirectMessageTurnServerDto([$"turn://{host}:{network.TurnUdpPort}?transport=udp"],
            username, credential, relayPorts.MinimumPort, relayPorts.MaximumPort);
    }

    private static string AuthorityHost(string? configuredHost, string fallbackHost)
    {
        var host = string.IsNullOrWhiteSpace(configuredHost) ? fallbackHost : configuredHost.Trim();
        return host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
    }

    private static async Task<IResult> PublishKeysAsync(HttpContext context, DirectMessageStore store,
        DirectMessageWatcherRegistry watchers, Rokat.Application.Security.ISecurityStore security,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<PublishDirectMessageKeysRequest>(cancellationToken)
                      ?? throw Invalid();
        ValidateKeys(request);
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        var server = await security.GetServerSettingsAsync(cancellationToken);
        if (server is null || principal.DeviceId is not { } deviceId ||
            !VerifyIdentity(server.InstanceId, principal.UserId, deviceId, request)) throw Invalid();
        var result = await store.PublishKeysAsync(principal, request, cancellationToken);
        watchers.RemoveOtherGenerations(principal.UserId, principal.DeviceId.GetValueOrDefault(), result.Generation);
        return Results.Ok(result);
    }

    private static async Task<IResult> PeerAsync(HttpContext context, Guid peerId, DirectMessageStore store,
        DirectMessageWatcherRegistry watchers, CancellationToken cancellationToken) =>
        Results.Ok(await store.GetPeerAsync(UserId(context), peerId, watchers.IsOnline, cancellationToken));

    private static async Task<IResult> BlockAsync(HttpContext context, Guid peerId, DirectMessageStore store,
        DirectMessageWatcherRegistry watchers, IHubContext<DirectMessagesHub> hub, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<SetDirectMessageBlockRequest>(cancellationToken)
                      ?? throw Invalid();
        if (request.InboxId == Guid.Empty) throw Invalid();
        await store.SetBlockAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), peerId,
            request.InboxId, request.Blocked, cancellationToken);
        // Only the owner's devices may learn whose block flag changed.
        await NotifyWatchersAsync(hub, watchers.Connections(UserId(context)), loggerFactory, context,
            "BlockChanged", cancellationToken, peerId);
        await NotifyWatchersAsync(hub, watchers.Connections(peerId), loggerFactory, context,
            "BlockChanged", cancellationToken);
        return Results.Ok(await store.GetPeerAsync(UserId(context), peerId, watchers.IsOnline, cancellationToken));
    }

    private static async Task<IResult> ClaimPreKeyAsync(HttpContext context, Guid peerId, DirectMessageStore store,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<ClaimDirectMessagePreKeyRequest>(cancellationToken)
                      ?? throw Invalid();
        if (request.InboxId == Guid.Empty || request.ExpectedGeneration < 1 || request.RequestId == Guid.Empty ||
            request.RecipientInboxId == Guid.Empty)
            throw Invalid();
        return Results.Ok(await store.ClaimPreKeyAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            peerId, request, cancellationToken));
    }

    private static async Task<IResult> SendAsync(HttpContext context, DirectMessageStore store,
        DirectMessageWatcherRegistry watchers, IHubContext<DirectMessagesHub> hub, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<SendDirectMessageRequest>(cancellationToken)
                      ?? throw Invalid();
        ValidateEnvelope(request);
        var result = await store.SendAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), request,
            cancellationToken);
        if (result.Status == DirectMessageDeliveryStatus.Queued)
            await NotifyWatchersAsync(hub, (string[])[.. watchers.Connections(request.RecipientUserId)
                    .Concat(watchers.Connections(UserId(context))).Distinct(StringComparer.Ordinal)], loggerFactory,
                context, "EnvelopeQueued", cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> ReadPendingAsync(HttpContext context, DirectMessageStore store,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.Query["inboxId"], out var inboxId) || inboxId == Guid.Empty ||
            !long.TryParse(context.Request.Query["after"], NumberStyles.None, CultureInfo.InvariantCulture,
                out var after) ||
            !int.TryParse(context.Request.Query["limit"], NumberStyles.None, CultureInfo.InvariantCulture,
                out var limit)) throw Invalid();
        return Results.Json(await store.ReadPendingAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            inboxId, after, limit, cancellationToken), EnvelopePageJson);
    }

    private static async Task<IResult> AcknowledgeAsync(HttpContext context, Guid senderId, Guid envelopeId,
        DirectMessageStore store, DirectMessageWatcherRegistry watchers,
        IHubContext<DirectMessagesHub> hub, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<DirectMessageInboxRequest>(cancellationToken)
                      ?? throw Invalid();
        if (request.InboxId == Guid.Empty) throw Invalid();
        var (receipt, newlyDelivered) = await store.AcknowledgeAsync(
            RokatAccessAuthenticationHandler.RequirePrincipal(context), senderId, envelopeId, request.InboxId,
            cancellationToken);
        if (newlyDelivered)
            await NotifyWatchersAsync(hub, watchers.Connections(senderId), loggerFactory,
                context, "EnvelopeAcknowledged", cancellationToken);

        return Results.Ok(receipt);
    }

    private static async Task NotifyWatchersAsync(IHubContext<DirectMessagesHub> hub,
        IReadOnlyList<string> connections, ILoggerFactory loggerFactory, HttpContext context, string kind,
        CancellationToken cancellationToken, Guid? blockPeerId = null)
    {
        if (connections.Count == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(NotificationTimeout);
        try
        {
            await hub.Clients.Clients(connections).SendAsync(DirectMessagesHub.DirectMessagesChangedEvent,
                new DirectMessagesChangedNotice(blockPeerId), deadline.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            var now = Environment.TickCount64;
            long suppressed;
            lock (NotificationLogGate)
            {
                var previous = NotificationFailures.GetValueOrDefault(kind);
                if (now < previous.NextLogAt)
                {
                    NotificationFailures[kind] = (previous.NextLogAt, previous.Suppressed + 1);
                    return;
                }

                suppressed = previous.Suppressed;
                NotificationFailures[kind] = (now + 60_000, 0);
            }

            loggerFactory.CreateLogger(typeof(DirectMessageEndpoints)).LogWarning(
                "Direct-message notification failed after persistence. Operation={Operation} FailureCode={FailureCode} " +
                "RequestId={RequestId} NotificationKind={NotificationKind} ConnectionCount={ConnectionCount} " +
                "SuppressedFailures={SuppressedFailures} ErrorType={ErrorType}",
                "DirectMessageNotifyWatchers", "WatcherNotificationFailed", ApiProblemResults.GetRequestId(context),
                kind, connections.Count, suppressed, exception.GetType().Name);
        }
    }

    private static async Task<IResult> ReceiptAsync(HttpContext context, Guid envelopeId, DirectMessageStore store,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.Query["inboxId"], out var inboxId) || inboxId == Guid.Empty)
            throw Invalid();
        return Results.Ok(await store.ReceiptAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            envelopeId, inboxId, cancellationToken));
    }

    /// <summary>Rejects invalid device signatures before they can poison the public directory for a whole profile.</summary>
    internal static bool VerifyIdentity(Guid instance, Guid user, Guid device, PublishDirectMessageKeysRequest request)
    {
        try
        {
            var keyBytes = Convert.FromBase64String(request.ProfilePublicKey);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(keyBytes, out var read);
            if (read != keyBytes.Length || key.ExportParameters(false).Curve.Oid.Value !=
                ECCurve.NamedCurves.nistP256.Oid.Value) return false;
            var input = Encoding.UTF8.GetBytes($"Rokat device\n{instance:N}\n{user:N}\n{device:N}\n{request.InboxId:N}\n" +
                $"{request.Identity.Curve25519IdentityKey}\n{request.Identity.Ed25519IdentityKey}");
            return key.VerifyData(input, Convert.FromBase64String(request.DeviceSignature), HashAlgorithmName.SHA256);
        }
        catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private static void ValidateKeys(PublishDirectMessageKeysRequest request)
    {
        if (request.InboxId == Guid.Empty || request.ExpectedGeneration < 0 || request.Identity is null ||
            request.ProfilePublicKey is not { Length: > 0 and <= 256 } ||
            request.DeviceSignature is not { Length: > 0 and <= 128 } ||
            request.FallbackKey is null || request.OneTimeKeys is null ||
            request.OneTimeKeys.Count > DirectMessageLimits.MaxOneTimeKeys)
            throw Invalid();
        ValidateBase64(request.Identity.Curve25519IdentityKey, 32);
        ValidateBase64(request.Identity.Ed25519IdentityKey, 32);
        ValidatePrekey(request.FallbackKey);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in request.OneTimeKeys)
        {
            ValidatePrekey(key);
            if (!ids.Add(key.KeyId) || key.KeyId == request.FallbackKey.KeyId) throw Invalid();
        }
    }

    private static void ValidatePrekey(DirectMessagePreKey key)
    {
        if (key is null || string.IsNullOrWhiteSpace(key.KeyId) || key.KeyId.Length > 64) throw Invalid();
        ValidateBase64(key.PublicKey, 32);
        ValidateBase64(key.Signature, 64);
    }

    private static void ValidateEnvelope(SendDirectMessageRequest request)
    {
        if (request.InboxId == Guid.Empty || request.RecipientUserId == Guid.Empty || request.EnvelopeId == Guid.Empty ||
            request.Copies is not { Count: > 0 and <= DirectMessageLimits.MaxCopies })
            throw Invalid();
        foreach (var copy in request.Copies)
        {
            if (copy is null || copy.RecipientInboxId == Guid.Empty || copy.RecipientGeneration < 1 ||
                copy.SessionId is not { Length: 43 } || copy.MessageType is < 0 or > 1 ||
                copy.Ciphertext is not { Length: > 0 and <= DirectMessageLimits.MaxEnvelopeCharacters }) throw Invalid();
            ValidateBase64(copy.SessionId, 32);
            ValidateBase64(copy.Ciphertext, null);
        }
    }

    private static void ValidateBase64(string value, int? exactLength)
    {
        if (!DirectMessageBase64.IsCanonical(value, exactLength)) throw Invalid();
    }

    private static Guid UserId(HttpContext context) =>
        RokatAccessAuthenticationHandler.RequirePrincipal(context).UserId;

    private static TextChannelException Invalid() =>
        new(ApiErrorCodes.MessageInvalid, "The direct-message request is invalid.");
}

/// <summary>Limits authenticated direct-message API operations per profile and operation family.</summary>
public sealed class DirectMessageRequestBudgetFilter(ApiProtection protection) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context.HttpContext);
        var route = context.HttpContext.GetEndpoint() is RouteEndpoint endpoint
            ? endpoint.RoutePattern.RawText ?? ""
            : context.HttpContext.Request.Path.Value ?? "";
        var operation = route.EndsWith("/claim", StringComparison.OrdinalIgnoreCase)
            ? "claim"
            : route.EndsWith("/keys", StringComparison.OrdinalIgnoreCase)
                ? "keys"
                : route.EndsWith("/envelopes", StringComparison.OrdinalIgnoreCase) &&
                  HttpMethods.IsPost(context.HttpContext.Request.Method)
                    ? "send"
                    : "queries";
        var allowance = operation switch
        {
            "claim" => 64,
            "keys" => 20,
            "send" => 120,
            _ => 300
        };
        if (!protection.TryConsume("direct-message." + operation, principal.UserId.ToString("D"), allowance,
                allowance / 60d))
            throw new TextChannelException(ApiErrorCodes.RateLimited,
                "The direct-message request budget is exhausted.");
        return next(context);
    }
}
