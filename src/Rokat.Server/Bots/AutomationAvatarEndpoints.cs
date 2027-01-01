using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Security;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Bots;

/// <summary>Accepts bounded multipart avatar bytes without exposing general human profile editing to machines.</summary>
public static class AutomationAvatarEndpoints
{
    public static void MapAutomationAvatarEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        runtime.MapPut("/api/v1/bots/me/avatar", async (HttpContext context, AutomationAvatarService avatars,
            CancellationToken ct) =>
        {
            var request = await ReadAsync(context, ct);
            return Results.Ok(await avatars.EditBotAsync(BotRuntimeEndpoints.RequireBot(context), request.RequestId,
                request.ExpectedVersion, request.Bytes, request.ContentType, request.Remove, request.Crop, ct));
        });
        endpoints.MapGet("/api/v1/admin/incoming-webhooks/{id:guid}/avatar",
            async (HttpContext context, Guid id, AutomationAvatarService avatars, CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await avatars.GetWebhookAvatarAsync(id, ct));
            })
            .RequireAuthorization("rokat-admin")
            .WithMetadata(new AdministrationEndpointAccess(RequiredPermission: ChannelPermission.ManageIntegrations));
        endpoints.MapPut("/api/v1/admin/incoming-webhooks/{id:guid}/avatar", async (HttpContext context, Guid id,
            AutomationAvatarService avatars, CancellationToken ct) =>
        {
            var request = await ReadAsync(context, ct);
            return Results.Ok(await avatars.EditWebhookAsync(
                AutomationEndpointActors.AdministrationSession(context),
                id, request.RequestId, request.ExpectedVersion, request.Bytes, request.ContentType, request.Remove,
                request.Crop, ct));
        });
    }

    private static async Task<AvatarUpload> ReadAsync(HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasFormContentType ||
            context.Request.ContentLength > AvatarConstants.MaximumUploadBytes + 65536)
            throw new ArgumentException("A bounded multipart avatar update is required.");
        var form = await context.Request.ReadFormAsync(new FormOptions
        {
            MultipartBodyLengthLimit = AvatarConstants.MaximumUploadBytes + 65536,
            ValueLengthLimit = 2048,
            MemoryBufferThreshold = 65536
        }, ct);
        if (!Guid.TryParse(form["requestId"], out var requestId) || requestId == Guid.Empty ||
            !long.TryParse(form["expectedProfileVersion"], out var version) ||
            !bool.TryParse(form["removeAvatar"], out var remove) ||
            form.Files.Count > 1 ||
            form.Files.Any(x => x.Name != "avatar")) throw new ArgumentException("Invalid avatar input.");
        ApiProblemResults.SetRequestId(context, requestId);
        var file = form.Files.GetFile("avatar");
        if (remove == file is not null || file?.Length is <= 0 or > AvatarConstants.MaximumUploadBytes)
            throw new ArgumentException("Choose an avatar upload or removal.");
        byte[]? bytes = null;
        if (file is not null)
        {
            bytes = new byte[checked((int)file.Length)];
            await using var input = file.OpenReadStream();
            await input.ReadExactlyAsync(bytes, ct);
        }

        var rawCrop = form["avatarCrop"].ToString();
        var crop = rawCrop.Length == 0
            ? null
            : JsonSerializer.Serialize(
                JsonSerializer.Deserialize<ProfileCropDto>(rawCrop,
                    JsonSerializerOptions.Web));
        return new AvatarUpload(requestId, version, bytes, file?.ContentType, remove, crop);
    }

    private sealed record AvatarUpload(
        Guid RequestId,
        long ExpectedVersion,
        byte[]? Bytes,
        string? ContentType,
        bool Remove,
        string? Crop);
}
