using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Moderation;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes profile-session automoderation administration and individually authorized journal projections.</summary>
public static class AutoModEndpoints
{
    public static void MapAutoModEndpoints(this IEndpointRouteBuilder endpoints)
    {
        const string prefix = "/api/v1/automod";
        endpoints.MapPut(prefix + "/settings", async (HttpContext c, UpdateAutoModSettingsRequest r,
            IAutoModStore s, IHubContext<AppHub, IAppClient> hub, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var result = await s.UpdateSettingsAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), r, ct);
            await hub.Clients.All.AutoModSettingsChanged(result);
            return Results.Ok(result);
        });
        endpoints.MapGet(prefix + "/catalog", (HttpContext c, IAutoModStore s, CancellationToken ct) =>
            Run(c, () => s.GetCatalogAsync(TextChannelEndpoints.UserId(c), ct)));
        endpoints.MapGet(prefix + "/rules", (HttpContext c, IAutoModStore s, CancellationToken ct) =>
            Run(c, () => s.GetRulesAsync(TextChannelEndpoints.UserId(c), ct)));
        endpoints.MapPost(prefix + "/rules",
            (HttpContext c, AutoModRuleWriteRequest r, IAutoModStore s, CancellationToken ct) =>
                Run(c, () => s.WriteRuleAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), null, r, ct),
                    r.RequestId));
        endpoints.MapPut(prefix + "/rules/{id:guid}",
            (HttpContext c, Guid id, AutoModRuleWriteRequest r, IAutoModStore s, CancellationToken ct) =>
                Run(c, () => s.WriteRuleAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), id, r, ct),
                    r.RequestId));
        endpoints.MapDelete(prefix + "/rules/{id:guid}", (HttpContext c, Guid id,
                [Microsoft.AspNetCore.Mvc.FromBody] AutoModRuleDeleteRequest r, IAutoModStore s,
                CancellationToken ct) =>
            Run(c, async () =>
            {
                await s.DeleteRuleAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), id, r, ct);
                return true;
            }, r.RequestId));
        endpoints.MapPost(prefix + "/test",
            (HttpContext c, AutoModTestRequest r, IAutoModStore s, CancellationToken ct) =>
                Run(c, () => s.TestAsync(TextChannelEndpoints.UserId(c), r, ct)));
        foreach (var suffix in new[] { "/events", "/events/export" })
            endpoints.MapGet(prefix + suffix, (HttpContext c, string? cursor, int? limit, Guid? userId,
                Guid? ruleId, AutoModTrigger? trigger, AutoModActionKind? action, DateTimeOffset? from,
                DateTimeOffset? to, IAutoModStore s, CancellationToken ct) => Run(c, () =>
                s.GetEventsAsync(TextChannelEndpoints.UserId(c),
                    new AutoModEventQuery(cursor, limit ?? 30, userId, ruleId, trigger, action, from, to), ct)));
        endpoints.MapGet(prefix + "/events/{id:guid}",
            (HttpContext c, Guid id, IAutoModStore s, CancellationToken ct) =>
                Run(c, () => s.GetEventAsync(TextChannelEndpoints.UserId(c), id, ct)));
        endpoints.MapPut(prefix + "/events/{id:guid}/false-positive", (HttpContext c, Guid id,
            AutoModFalsePositiveRequest r, IAutoModStore s, CancellationToken ct) => Run(c, () =>
            s.ReviewEventAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), id, r, ct), r.RequestId));
        endpoints.MapGet("/api/v1/members/{userId:guid}/timeout", (HttpContext c, Guid userId,
                IAutoModStore s, CancellationToken ct) =>
            Run(c, () => s.GetTimeoutAsync(TextChannelEndpoints.UserId(c), userId, ct)));
        endpoints.MapPut("/api/v1/members/{userId:guid}/timeout", (HttpContext c, Guid userId,
            MemberTimeoutRequest r, IAutoModStore s, CancellationToken ct) => Run(c, () =>
            s.SetTimeoutAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), userId, r, ct), r.RequestId));
    }

    private static async Task<IResult> Run<T>(HttpContext context, Func<Task<T>> run, Guid? requestId = null)
    {
        if (requestId.HasValue) ApiProblemResults.SetRequestId(context, requestId.Value);
        return Results.Ok(await run());
    }
}
