using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Security;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Bots;

/// <summary>Maps administrator installation consent and independently authenticated bot lifecycle endpoints.</summary>
public static class BotInstallationEndpoints
{
    private static readonly JsonSerializerOptions StrictJson = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };

    public static void MapBotInstallationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        var admin = endpoints.MapGroup("/api/v1/admin").RequireAuthorization("rokat-admin")
            .WithMetadata(new AdministrationEndpointAccess(RequiredPermission: ChannelPermission.ManageIntegrations));
        admin.MapPost("/integration-installations",
            async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.CreateAsync(AdminSession(ctx),
                    await ReadAsync<CreateBotInstallationRequest>(ctx, ct), ct)));
        admin.MapGet("/integration-installations/{id:guid}",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.GetIntentAsync(AdminSession(ctx), id, ct)));
        admin.MapPost("/integration-installations/{id:guid}/approve",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.ApproveAsync(AdminSession(ctx), id,
                    await ReadAsync<ApproveBotInstallationRequest>(ctx, ct), ct)));
        admin.MapPost("/integration-installations/{id:guid}/cancel",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.CancelAsync(AdminSession(ctx), id,
                    await ReadAsync<BotInstallationMutationRequest>(ctx, ct), ct)));
        admin.MapGet("/integrations/assignable-roles",
            async (HttpContext ctx, RokatDbContext db, CancellationToken ct) =>
            {
                var administrator = (AdministrationPrincipal)ctx.Items[typeof(AdministrationPrincipal)]!;
                var roles = await db.Roles.AsNoTracking().Where(x => x.IncomingWebhookId == null &&
                                                                     x.Id != Domain.Channels.ChannelDefaults
                                                                         .CreatorRoleId &&
                                                                     x.Id != Domain.Channels.ChannelDefaults
                                                                         .EveryoneRoleId &&
                                                                     (x.PermissionMask & BotResourceGrantPolicy
                                                                         .ProtectedPermissions) == 0)
                    .OrderBy(x => x.Position).ToArrayAsync(ct);
                var protection = new AdministrationProtection(db);
                var result = new List<RoleDto>();
                foreach (var role in roles)
                {
                    try
                    {
                        await protection.RequireRoleChangeAsync(administrator.UserId, role.Id, role.PermissionMask, ct);
                    }
                    catch (TextChannelException)
                    {
                        continue;
                    }

                    result.Add(new RoleDto(role.Id, role.Name,
                        (Rokat.Contracts.Channels.ChannelPermission)role.PermissionMask,
                        role.Version, role.Position, role.Color));
                }

                return Results.Ok(result);
            });
        admin.MapGet("/integrations", async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(AdminSession(ctx), ct)));
        admin.MapGet("/integrations/{id:guid}",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.GetAsync(AdminSession(ctx), id, ct)));
        admin.MapPut("/integrations/{id:guid}",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.UpdateAsync(AdminSession(ctx), id,
                    await ReadAsync<UpdateBotInstallationRequest>(ctx, ct), ct)));
        admin.MapPut("/integrations/{id:guid}/profile",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.RenameAsync(AdminSession(ctx), id,
                    await ReadAsync<UpdateBotLocalProfileRequest>(ctx, ct), ct)));
        admin.MapPost("/integrations/{id:guid}/refresh-configuration",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.RefreshManifestAsync(AdminSession(ctx), id,
                    await ReadAsync<BotInstallationMutationRequest>(ctx, ct), ct)));
        admin.MapPost("/integrations/{id:guid}/enable",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.SetEnabledAsync(AdminSession(ctx), id,
                    await ReadAsync<BotInstallationMutationRequest>(ctx, ct), true, ct)));
        admin.MapPost("/integrations/{id:guid}/disable",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.SetEnabledAsync(AdminSession(ctx), id,
                    await ReadAsync<BotInstallationMutationRequest>(ctx, ct), false, ct)));
        admin.MapDelete("/integrations/{id:guid}",
            async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
            {
                await service.DeleteAsync(AdminSession(ctx), id,
                    await ReadAsync<BotInstallationMutationRequest>(ctx, ct), ct);
                return Results.NoContent();
            });

        endpoints.MapPost("/api/v1/bots/installations/{id:guid}/exchange",
                async (HttpContext ctx, Guid id, IBotInstallationService service, CancellationToken ct) =>
                    Results.Ok(
                        await service.ExchangeAsync(id, await ReadAsync<BotInstallationExchangeRequest>(ctx, ct), ct)))
            .AllowAnonymous();
        endpoints.MapPost("/api/v1/bots/auth/token",
            async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.TokenAsync(await ReadAsync<BotTokenRequest>(ctx, ct), ct))).AllowAnonymous();
        endpoints.MapPost("/api/v1/bots/credentials/rotate",
                async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
                    Results.Ok(await service.RotateAsync(await ReadAsync<BotCredentialRotationRequest>(ctx, ct), ct)))
            .AllowAnonymous();
        runtime.MapGet("/api/v1/bots/me",
            async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.GetSelfAsync(Bot(ctx), ct)));
        runtime.MapPut("/api/v1/bots/me/profile",
            async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
                Results.Ok(await service.EditOwnProfileAsync(Bot(ctx),
                    await ReadAsync<BotOwnProfileUpdateRequest>(ctx, ct), ct)));
        runtime.MapPost("/api/v1/bots/manifest-proposals",
            async (HttpContext ctx, IBotInstallationService service, CancellationToken ct) =>
            {
                await service.ProposeManifestAsync(Bot(ctx), await ReadAsync<BotManifestProposalRequest>(ctx, ct), ct);
                return Results.NoContent();
            });
    }

    private static Guid AdminSession(HttpContext context)
    {
        return context.Items.TryGetValue(typeof(AdministrationPrincipal), out var value) &&
               value is AdministrationPrincipal principal
            ? principal.SessionId
            : throw new ConnectionSecurityException("Administrator authentication is required.", "Forbidden");
    }

    private static BotPrincipal Bot(HttpContext context)
    {
        return context.Items.TryGetValue(typeof(BotPrincipal), out var value) && value is BotPrincipal principal
            ? principal
            : throw new ConnectionSecurityException("Bot authentication is required.", "BotCredentialsInvalid");
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, CancellationToken ct)
    {
        if (!context.Request.HasJsonContentType()) throw new JsonException("JSON is required.");
        try
        {
            var result = await context.Request.ReadFromJsonAsync<T>(StrictJson, ct) ??
                         throw new JsonException("A request is required.");
            var requestId = typeof(T).GetProperty("RequestId")?.GetValue(result);
            if (requestId is Guid id) ApiProblemResults.SetRequestId(context, id);
            return result;
        }
        finally
        {
            context.Response.Headers.CacheControl = "no-store";
        }
    }
}
