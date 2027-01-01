using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing.Template;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Runs the explicitly granted JSON API handlers over SignalR with the same current permissions and receipts.</summary>
public sealed class BotHubRequestDispatcher
{
    private readonly EndpointDataSource _endpoints;
    private readonly Lazy<IReadOnlyDictionary<string, RouteEndpointMatcher[]>> _routeMatchers;

    public BotHubRequestDispatcher(EndpointDataSource endpoints)
    {
        _endpoints = endpoints;
        _routeMatchers = new Lazy<IReadOnlyDictionary<string, RouteEndpointMatcher[]>>(BuildRouteMatchers,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public async Task<BotHubResponse> ExecuteAsync(BotPrincipal principal, BotHubRequest request,
        HttpContext origin, string token, IServiceProvider services, CancellationToken ct)
    {
        if (request is not { Path.Length: <= 131072 } ||
            request.Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE") ||
            !request.Path.StartsWith("/api/v1/", StringComparison.Ordinal) ||
            request.Path.Split('?')[0].IndexOfAny(['\\', '#', '%']) >= 0)
            throw new TextChannelException("InvalidRequest", "A local JSON operation is required.");
        var split = request.Path.IndexOf('?');
        var path = split < 0 ? request.Path : request.Path[..split];
        var query = split < 0 ? "" : request.Path[split..];
        if (path.Contains("/files", StringComparison.Ordinal) || path.Contains("/uploads", StringComparison.Ordinal) ||
            path.StartsWith("/api/v1/bots/auth/", StringComparison.Ordinal) ||
            path.StartsWith("/api/v1/bots/credentials/", StringComparison.Ordinal) || path == "/api/v1/bots/updates" ||
            path.EndsWith("/avatar", StringComparison.Ordinal))
            throw new TextChannelException("Forbidden", "This operation is not available over the bot connection.");
        var body = request.Body is { } json ? Encoding.UTF8.GetBytes(json.GetRawText()) : [];
        if (body.Length > 65536) throw new TextChannelException("InvalidRequest", "The JSON envelope is too large.");
        foreach (var candidate in _routeMatchers.Value.GetValueOrDefault(request.Method) ?? [])
        {
            var (endpoint, requestDelegate, matcher, guidParameters) = candidate;
            var values = new RouteValueDictionary();
            if (!matcher.TryMatch(path, values)) continue;
            if (guidParameters.Any(name => !Guid.TryParse(values[name]?.ToString(), out _))) continue;
            await using var input = new MemoryStream(body, false);
            await using var output = new MemoryStream();
            var context = new DefaultHttpContext
            {
                RequestServices = services,
                RequestAborted = ct,
                User = origin.User,
                TraceIdentifier = Guid.NewGuid().ToString("N"),
                Items =
                {
                    [typeof(BotPrincipal)] = principal,
                    [typeof(SessionPrincipal)] = principal.ToSessionPrincipal()
                }
            };
            context.Request.Headers.Authorization = "Bearer " + token;
            context.Request.Method = request.Method;
            context.Request.Scheme = origin.Request.Scheme;
            context.Request.Host = origin.Request.Host;
            context.Request.Path = path;
            context.Request.QueryString = new QueryString(query);
            context.Request.RouteValues = values;
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new JsonBodyDetection(body.Length > 0));
            context.Request.Body = input;
            context.Request.ContentLength = body.Length;
            context.Request.ContentType = "application/json";
            context.Response.Body = output;
            context.SetEndpoint(endpoint);
            try
            {
                var routes = new BotRouteAccessMiddleware(requestDelegate);
                await new ProtectionProfileMiddleware(c => routes.InvokeAsync(c,
                        services.GetRequiredService<IBotAccessStore>(),
                        services.GetRequiredService<IChannelAuthorizationStore>(),
                        services.GetRequiredService<RokatDbContext>()))
                    .InvokeAsync(context, services.GetRequiredService<ApiProtection>());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                output.SetLength(0);
                await ApiProblemResults.From(exception, context).ExecuteAsync(context);
            }

            JsonElement? result = null;
            if (output.Length > 0)
            {
                output.Position = 0;
                using var document = await JsonDocument.ParseAsync(output, cancellationToken: ct);
                result = document.RootElement.Clone();
            }

            _ = int.TryParse(context.Response.Headers.RetryAfter, out var retryAfter);
            return new BotHubResponse(context.Response.StatusCode, result, Math.Max(0, retryAfter));
        }

        throw new TextChannelException("Forbidden", "This JSON operation is unavailable to bot sessions.");
    }

    private Dictionary<string, RouteEndpointMatcher[]> BuildRouteMatchers()
    {
        var routesByMethod = new Dictionary<string, List<RouteEndpointMatcher>>(StringComparer.Ordinal);
        foreach (var endpoint in _endpoints.Endpoints.OfType<RouteEndpoint>())
        {
            var requestDelegate = endpoint.RequestDelegate;
            if (requestDelegate is null || endpoint.Metadata.GetMetadata<HttpMethodMetadata>() is not { } methods)
                continue;

            // Never grant the general human/admin API through a caller-controlled route.
            var pattern = endpoint.RoutePattern.RawText ?? "";
            var sharedMessageRoute = pattern is "/api/v1/channels/{channelId:guid}/messages" or
                "/api/v1/channels/{channelId:guid}/messages/{messageId:guid}" or
                "/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/reactions";
            if (endpoint.Metadata.GetMetadata<BotRuntimeEndpointAccess>() is null && !sharedMessageRoute) continue;

            var matcher = new TemplateMatcher(TemplateParser.Parse(pattern),
                new RouteValueDictionary(endpoint.RoutePattern.Defaults));
            var guidParameters = endpoint.RoutePattern.Parameters
                .Where(parameter => parameter.ParameterPolicies.Any(policy => policy.Content == "guid"))
                .Select(parameter => parameter.Name).ToArray();
            var candidate = new RouteEndpointMatcher(endpoint, requestDelegate, matcher, guidParameters);
            foreach (var method in methods.HttpMethods)
            {
                if (!routesByMethod.TryGetValue(method, out var routes))
                    routesByMethod.Add(method, routes = []);
                routes.Add(candidate);
            }
        }

        return routesByMethod.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Holds an allowed endpoint and its parsed route matcher for repeated bot requests.</summary>
    private sealed record RouteEndpointMatcher(
        RouteEndpoint Endpoint,
        RequestDelegate RequestDelegate,
        TemplateMatcher Matcher,
        string[] GuidParameters);

    /// <summary>Declares whether the in-memory JSON envelope contains a body for the shared API binder.</summary>
    private sealed class JsonBodyDetection(bool hasBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => hasBody;
    }
}
