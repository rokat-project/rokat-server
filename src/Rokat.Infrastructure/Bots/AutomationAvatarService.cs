using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Updates only automation avatars through the shared bounded decoder and current transaction-scoped consent.</summary>
public sealed class AutomationAvatarService(
    RokatDbContext database,
    AvatarFileStorage files,
    IFileUploadAdmission admission,
    TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<AutomationAvatarDto> EditBotAsync(BotPrincipal actor, Guid requestId, long expectedProfileVersion,
        byte[]? data, string? contentType, bool remove, string? cropJson, CancellationToken ct)
    {
        return EditAsync(requestId, expectedProfileVersion, data, contentType, remove, cropJson, async token =>
        {
            await BotResourceAccess.RequireAsync(database, actor, "", null, null, clock, token);
            return actor.UserId;
        }, ct);
    }

    public Task<AutomationAvatarDto> EditWebhookAsync(Guid sessionId, Guid webhookId, Guid requestId,
        long expectedProfileVersion, byte[]? data, string? contentType, bool remove, string? cropJson,
        CancellationToken ct)
    {
        return EditAsync(requestId, expectedProfileVersion, data, contentType, remove, cropJson, async token =>
        {
            await AdministrationStoreAccess.RequireAsync(database, sessionId, ChannelPermission.ManageIntegrations,
                clock, token);
            await database.IncomingWebhooks.Where(x => x.Id == webhookId && !x.Deleted)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version), token);
            return await database.IncomingWebhooks.AsNoTracking().Where(x => x.Id == webhookId && !x.Deleted)
                .Select(x => x.ProfileId).SingleOrDefaultAsync(token) is var id && id != Guid.Empty
                ? id
                : throw new TextChannelException("WebhookNotFound", "The webhook is unavailable.");
        }, ct);
    }

    /// <summary>Reads avatar metadata for the active webhook author.</summary>
    public async Task<AutomationAvatarDto> GetWebhookAvatarAsync(Guid webhookId, CancellationToken ct)
    {
        var profile = await (from webhook in database.IncomingWebhooks.AsNoTracking()
                             join user in database.Users.AsNoTracking() on webhook.ProfileId equals user.Id
                             where webhook.Id == webhookId && !webhook.Deleted
                             select new
                             {
                                 user.Id,
                                 user.AvatarVersion,
                                 HasAvatar = user.AvatarStorageKey != null,
                                 user.ProfileVersion,
                                 user.AvatarCropJson
                             }).SingleOrDefaultAsync(ct);

        if (profile is null)
            throw new TextChannelException("WebhookNotFound", "The webhook is unavailable.");
        var crop = string.IsNullOrWhiteSpace(profile.AvatarCropJson)
            ? null
            : JsonSerializer.Deserialize<ProfileCropDto>(profile.AvatarCropJson, Json);
        return new AutomationAvatarDto(profile.Id, profile.AvatarVersion, profile.HasAvatar, profile.ProfileVersion,
            crop);
    }

    private async Task<AutomationAvatarDto> EditAsync(Guid requestId, long expectedProfileVersion,
        byte[]? data, string? contentType, bool remove, string? cropJson, Func<CancellationToken, Task<Guid>> authorize,
        CancellationToken ct)
    {
        if (requestId == Guid.Empty || expectedProfileVersion < 0 || remove == data is not null ||
            data is { Length: 0 } || data?.Length > AvatarConstants.MaximumUploadBytes)
            throw new TextChannelException("InvalidRequest", "A bounded avatar update and version are required.");
        ProfileDecoration.Validate(null, null, null, null, cropJson, null);
        Guid profileId;
        await using (var preflight = await database.BeginChannelMutationAsync(ct))
        {
            profileId = await authorize(ct);
            await preflight.CommitAsync(ct);
        }

        if (data is not null) await admission.RequireNewUploadAsync(ct);
        var staged = data is null ? null : await files.WriteAsync(data, contentType ?? "", ct);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ProfileId = profileId,
            ExpectedProfileVersion = expectedProfileVersion,
            Remove = remove,
            ContentType = contentType,
            Crop = cropJson,
            ContentHash = data is null ? null : Convert.ToHexStringLower(SHA256.HashData(data))
        }, Json)));
        try
        {
            await using var tx = await database.BeginChannelMutationAsync(ct);
            var target = await authorize(ct);
            if (target != profileId) throw new TextChannelException("Conflict", "The automation profile changed.");
            await SessionMutationAccess.LockUsersAsync(database, [target], ct);
            var receipt = await database.BotCommandReceipts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ActorId == target && x.RequestId == requestId, ct);
            if (receipt is not null)
            {
                if (receipt.Operation != "AutomationAvatar" || receipt.PayloadHash != fingerprint)
                    throw new TextChannelException("BotRequestConflict",
                        "The request identity was reused with different input.");
                await tx.CommitAsync(ct);
                if (staged is not null) files.Delete(staged.Key);
                return JsonSerializer.Deserialize<AutomationAvatarDto>(receipt.ResponseJson, Json)!;
            }

            var user = await database.Users.SingleAsync(x => x.Id == target, ct);
            if (user.ProfileVersion != expectedProfileVersion)
                throw new TextChannelException("ProfileVersionConflict", "The automation profile changed.");
            var old = user.AvatarStorageKey;
            user.EditProfile(new ProfileEdit(null, remove,
                staged is null ? null : new ProfileImageReplacement(staged.Key, staged.ContentType, staged.Size),
                false, null, null, null, null, null, cropJson, null));
            var result = new AutomationAvatarDto(user.Id, user.AvatarVersion, user.AvatarStorageKey is not null,
                user.ProfileVersion,
                string.IsNullOrWhiteSpace(user.AvatarCropJson)
                    ? null
                    : JsonSerializer.Deserialize<ProfileCropDto>(user.AvatarCropJson));
            database.BotCommandReceipts.Add(new BotCommandReceipt(target, requestId, "AutomationAvatar", fingerprint,
                JsonSerializer.Serialize(result, Json), clock.GetUtcNow()));
            await database.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            if (old is not null && old != staged?.Key) files.Delete(old);
            return result;
        }
        catch
        {
            // Preserve staged bytes when the commit outcome cannot be proven; ordinary orphan retention cleans them later.
            if (staged is null) throw;

            try
            {
                if (!await database.Users.AsNoTracking()
                        .AnyAsync(x => x.AvatarStorageKey == staged.Key, CancellationToken.None))
                    files.Delete(staged.Key);
            }
            catch (Exception)
            {
                // Cleanup is best effort. Preserve the original failure and retain uncertain files for orphan cleanup.
            }

            throw;
        }
    }
}
