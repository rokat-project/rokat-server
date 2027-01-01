using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Rokat.Sfu.Configuration;
using Rokat.Sfu.Contracts;
using Rokat.Sfu.Hosting;
using Rokat.Sfu.Rooms;
using Rokat.Sfu.Serialization;
using Rokat.Sfu.Transport;

var configuration = SfuOptions.FromEnvironment();
var expectedTokenBytes = configuration.Token is { Length: > 0 } token ? Encoding.UTF8.GetBytes(token) : [];
var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, SfuJsonContext.Default));
builder.Services.AddSingleton(configuration);
builder.Services.AddSingleton<PionNativeClient>();
builder.Services.AddSingleton<SfuRoom>();
builder.Services.AddHostedService<SfuLifetimeService>();

var app = builder.Build();
app.UseWebSockets();

app.MapGet("/health", async (HttpContext context, SfuRoom room) =>
{
    var isReady = room.IsReady;
    if (!isReady) context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    await context.Response.WriteAsJsonAsync(
        new StatusResponse(isReady ? "ready" : "starting"),
        SfuJsonContext.Default.StatusResponse);
});

app.MapGet("/stats", (HttpContext context, SfuRoom room) =>
    context.Response.WriteAsJsonAsync(room.GetSnapshot(), SfuJsonContext.Default.RoomSnapshot));

app.MapGet("/metrics", SfuProcessMetrics.Read);

app.Map("/rtc", async (HttpContext context, SfuRoom room, SfuOptions settings) =>
{
    var gatewayMode = string.Equals(context.Request.Query["gateway"], "1", StringComparison.Ordinal);
    if (gatewayMode && (settings.Token is not { Length: > 0 } || settings.Profile is not ("screen" or "media") ||
                        settings.SourceCount != settings.GatewaySourceCount))
    {
        context.Response.StatusCode = settings.Token is not { Length: > 0 }
            ? StatusCodes.Status401Unauthorized
            : StatusCodes.Status400BadRequest;
        return;
    }

    var authorized = settings.Token is { Length: > 0 } expectedToken
        ? HasValidToken(context, expectedToken.Length, expectedTokenBytes)
        : CanUseWithoutToken(context);
    if (!authorized)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    if (!room.IsReady)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return;
    }

    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
        app.Lifetime.ApplicationStopping);
    try
    {
        await room.ServePeerAsync(socket, lifetime.Token, gatewayMode);
    }
    catch (WebSocketException exception) when (exception.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
    {
    }
    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
    {
    }
});

await app.RunAsync();
return;

static bool HasValidToken(HttpContext context, int expectedLength, ReadOnlySpan<byte> expectedToken)
{
    var authorization = context.Request.Headers.Authorization.ToString();
    if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;

    var supplied = authorization.AsSpan("Bearer ".Length);
    return supplied.Length == expectedLength && CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(supplied.ToString()), expectedToken);
}

static bool CanUseWithoutToken(HttpContext context)
{
    var remoteAddress = context.Connection.RemoteIpAddress;
    if (remoteAddress is null || !IPAddress.IsLoopback(remoteAddress)) return false;

    return AreLoopbackForwardedAddresses(context.Request.Headers["Forwarded"], ParseForwardedHeader) &&
           AreLoopbackForwardedAddresses(context.Request.Headers["X-Forwarded-For"], ParseAddressList) &&
           AreLoopbackForwardedAddresses(context.Request.Headers["X-Real-IP"], ParseAddressList);
}

static bool AreLoopbackForwardedAddresses(Microsoft.Extensions.Primitives.StringValues values,
    Func<string, IEnumerable<string>?> parseAddresses)
{
    if (values.Count == 0) return true;

    var parsedAny = false;
    foreach (var value in values)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var addresses = parseAddresses(value);
        if (addresses is null) return false;
        foreach (var address in addresses)
        {
            parsedAny = true;
            if (!TryParseAddress(address, out var parsed) || !IPAddress.IsLoopback(parsed)) return false;
        }
    }

    return parsedAny;
}

static IEnumerable<string>? ParseForwardedHeader(string value)
{
    var addresses = new List<string>();
    foreach (var hop in value.Split(','))
    {
        var parameter = hop.Split(';').FirstOrDefault(item =>
            item.TrimStart().StartsWith("for=", StringComparison.OrdinalIgnoreCase));
        if (parameter is null) return null;
        addresses.Add(parameter[(parameter.IndexOf('=') + 1)..].Trim().Trim('"'));
    }

    return addresses;
}

static IEnumerable<string> ParseAddressList(string value) => value.Split(',');

static bool TryParseAddress(string value, out IPAddress address)
{
    value = value.Trim().Trim('"');
    if (IPAddress.TryParse(value, out address!)) return true;
    if (IPEndPoint.TryParse(value, out var endpoint))
    {
        address = endpoint.Address;
        return true;
    }

    address = IPAddress.None;
    return false;
}
