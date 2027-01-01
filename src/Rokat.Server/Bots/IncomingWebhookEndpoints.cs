using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;
using Rokat.Server.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Bots;

/// <summary>Maps administrator-owned webhook controls and token-addressed public webhook operations.</summary>
public static class IncomingWebhookEndpoints
{
    public static void MapIncomingWebhookEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var admin = endpoints.MapGroup("/api/v1/admin/integrations/webhooks").RequireAuthorization("rokat-admin")
            .WithMetadata(new AdministrationEndpointAccess(RequiredPermission: Permission.ManageIntegrations));
        admin.MapGet("",
            async (HttpContext c, EfIncomingWebhookService service, CancellationToken ct) =>
                Results.Ok(await service.ListAsync(Session(c), ct)));
        admin.MapPost("",
            async (HttpContext c, CreateIncomingWebhookRequest r, EfIncomingWebhookService service,
                BotInstallationOptions options, CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                var origin = RequireExternalOrigin(options);
                return Results.Ok(Advertise(await service.CreateAsync(Session(c), r, ct), origin));
            });
        admin.MapPut("/{id:guid}",
            async (HttpContext c, Guid id, UpdateIncomingWebhookRequest r, EfIncomingWebhookService service,
                CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                return Results.Ok(await service.UpdateAsync(Session(c), id, r, ct));
            });
        admin.MapPost("/{id:guid}/rotate", async (HttpContext c, Guid id, BotResourceMutationRequest r,
            EfIncomingWebhookService service, BotInstallationOptions options, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var origin = RequireExternalOrigin(options);
            return Results.Ok(Advertise(await service.RotateAsync(Session(c), id, r, ct), origin));
        });
        admin.MapDelete("/{id:guid}",
            async (HttpContext c, Guid id, [FromBody] BotResourceMutationRequest r, EfIncomingWebhookService service,
                CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                await service.DeleteAsync(Session(c), id, r, ct);
                return Results.NoContent();
            });
        var incoming = endpoints.MapGroup("/api/v1/incoming-webhooks/{id:guid}/{token}").AllowAnonymous()
            .AddEndpointFilter(async (context, next) =>
            {
                var c = context.HttpContext;
                c.Response.Headers.CacheControl = "no-store";
                if (!Guid.TryParse(c.Request.RouteValues["id"]?.ToString(), out var id))
                    throw Error("WebhookNotFound");
                var webhookToken = RouteToken(c);
                var budget = c.RequestServices.GetRequiredService<ApiProtection>();
                var service = c.RequestServices.GetRequiredService<EfIncomingWebhookService>();
                IncomingWebhook webhook;
                using (var authentication = budget.TryEnter("webhook.authentication", ApiProtection.ClientKey(c), 16, 128))
                {
                    if (authentication is null)
                        return RateLimited(c, "The webhook authentication budget is exhausted.");
                    webhook = await service.AuthenticateCredentialAsync(id, webhookToken, c.RequestAborted);
                }

                var key = webhook.Id.ToString("D");
                if (!budget.TryConsume("webhook.http", key, 120, 20))
                    return RateLimited(c, "The webhook budget is exhausted.");

                using var permit = budget.TryEnter("webhook.inflight", key, 8, 128);
                if (permit is null) return RateLimited(c, "The webhook concurrency budget is exhausted.");
                c.Items[typeof(IncomingWebhook)] = webhook;
                return await next(context);
            });
        incoming.MapGet("", (HttpContext c, Guid id, string token, EfIncomingWebhookService service,
            BotInstallationOptions options, CancellationToken ct) =>
        {
            var webhook = AdmittedWebhook(c);
            var origin = ExternalOrigin(options);
            var url = origin is null ? null : UriHelper.BuildAbsolute(origin.Scheme, new HostString(origin.Authority),
                c.Request.PathBase, new PathString(EfIncomingWebhookService.TokenEndpoint(id, token)));
            return ReadPublicDetailsAsync(webhook, url, service, ct);
        });
        incoming.MapPost("",
            async (HttpContext c, Guid id, string token, ExecuteIncomingWebhookRequest r, EfIncomingWebhookService service,
                CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                var message = await service.ExecuteAsync(id, token, r, ct);
                return Results.Ok(new SendMessageResult(ChannelContractMapper.ToContract(message)));
            });
        incoming.MapPost("/uploads", async (HttpContext c, Guid id, IncomingWebhookUploadRequest r,
            EfIncomingWebhookService service, FileUploadService uploads, IFileBlobStore blobs, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            if (r.RequestId == Guid.Empty) throw Error("InvalidRequest");
            var webhook = AdmittedWebhook(c);
            await service.RequireFileAccessAsync(webhook, ct);
            var upload = await uploads.CreateAsync(webhook.ProfileId, new FileUploadSpecification(
                    FileUploadPurpose.MessageAttachment,
                    webhook.ChannelId, r.FileName, r.ContentType, r.ExpectedLength),
                "webhook:" + r.RequestId.ToString("N"),
                ct);
            return Results.Ok(new FileUploadIntentDto(upload.UploadId,
                $"{EfIncomingWebhookService.TokenEndpoint(id, RouteToken(c))}/uploads/{upload.UploadId:D}/content",
                upload.ExpiresAt, blobs.MaximumFileSizeBytes));
        });
        incoming.MapGet("/uploads/{uploadId:guid}", async (HttpContext c, Guid uploadId,
            EfIncomingWebhookService service, RokatDbContext db, CancellationToken ct) =>
        {
            var webhook = AdmittedWebhook(c);
            await service.RequireFileAccessAsync(webhook, ct);
            var upload = await BotResourceFileEndpoints.RequireUploadAsync(db, webhook.ProfileId, uploadId, ct);
            return upload.ChannelId != webhook.ChannelId
                ? throw Error("Forbidden")
                : Results.Ok(await BotResourceFileEndpoints.StatusAsync(db, upload, ct));
        });
        incoming.MapPut("/uploads/{uploadId:guid}/content", async (HttpContext c, Guid id, Guid uploadId,
            EfIncomingWebhookService service, RokatDbContext db, IFileBlobStore blobs, CancellationToken ct) =>
        {
            var webhook = AdmittedWebhook(c);
            await service.RequireFileAccessAsync(webhook, ct);
            var upload = await BotResourceFileEndpoints.RequireUploadAsync(db, webhook.ProfileId, uploadId, ct);
            if (upload.ChannelId != webhook.ChannelId) throw Error("Forbidden");
            if (upload.State == FileUploadState.Completed)
                return Results.Ok(await BotResourceFileEndpoints.StatusAsync(db, upload, ct));

            if (c.Request.ContentLength != upload.ExpectedLength) throw Error("InvalidRequest");
            var webhookToken = RouteToken(c);
            await new FileUploadCompletion(db, blobs).CompleteAsync(upload,
                () => Task.FromResult<Stream>(new BotResourceFileEndpoints.NonDisposingStream(c.Request.Body)), ct,
                async (_, currentUpload, cancellationToken) =>
                {
                    var currentWebhook = await service.AuthenticateFileCompletionAsync(id, webhookToken,
                        cancellationToken);
                    if (!currentWebhook.AllowFiles || currentWebhook.ProfileId != currentUpload.UserId ||
                        currentWebhook.ChannelId != currentUpload.ChannelId)
                        throw Error("BotPermissionNotGranted");
                });
            return Results.Ok(await BotResourceFileEndpoints.StatusAsync(db, upload, ct));
        }).DisableAntiforgery();
    }

    private static Guid Session(HttpContext c)
    {
        return c.Items[typeof(AdministrationPrincipal)] is AdministrationPrincipal actor
            ? actor.SessionId
            : throw new SessionRevokedException();
    }

    private static string RouteToken(HttpContext context) =>
        context.Request.RouteValues["token"]?.ToString() ?? throw Error("WebhookNotFound");

    internal static Uri? ExternalOrigin(BotInstallationOptions options) =>
        Uri.TryCreate(options.PublicServerOrigin, UriKind.Absolute, out var origin) &&
        origin.Scheme == Uri.UriSchemeHttps && origin.UserInfo.Length == 0 && origin.AbsolutePath == "/" &&
        origin.Query.Length == 0 && origin.Fragment.Length == 0 ? origin : null;

    internal static Uri RequireExternalOrigin(BotInstallationOptions options) =>
        ExternalOrigin(options) ?? throw Error("WebhookHttpsRequired");

    private static IncomingWebhookSecretDto Advertise(IncomingWebhookSecretDto issued, Uri origin) =>
        issued with { Endpoint = new Uri(origin, issued.Endpoint).AbsoluteUri };

    private static async Task<IResult> ReadPublicDetailsAsync(IncomingWebhook webhook, string? url,
        EfIncomingWebhookService service, CancellationToken cancellationToken)
    {
        var allowedFields = await service.AllowedFieldsAsync(webhook, cancellationToken);
        return Results.Ok(new PublicIncomingWebhookDto(webhook.ChannelId, webhook.Name, webhook.Token, url,
            allowedFields));
    }

    private static IncomingWebhook AdmittedWebhook(HttpContext context)
    {
        return (IncomingWebhook)context.Items[typeof(IncomingWebhook)]!;
    }

    private static IResult RateLimited(HttpContext context, string detail)
    {
        context.Response.Headers.RetryAfter = "1";
        return ApiProblemResults.From(new TextChannelException("RateLimited", detail), context);
    }

    private static TextChannelException Error(string code)
    {
        return new TextChannelException(code, "The webhook operation is unavailable or unauthorized.");
    }

    private sealed record PublicIncomingWebhookDto(
        [property: JsonPropertyName("channel_id")] Guid ChannelId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("token")] string Token,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("allowed_fields")] IReadOnlyList<string> AllowedFields);
}
