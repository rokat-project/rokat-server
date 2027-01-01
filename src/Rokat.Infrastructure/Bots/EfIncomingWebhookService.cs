using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using EventType = Rokat.Domain.Channels.ChannelEventType;
using Permission = Rokat.Domain.Channels.ChannelPermission;
using Type = Rokat.Domain.Channels.ChannelType;

namespace Rokat.Infrastructure.Bots;

/// <summary>Creates independent fixed-target identities and serves public-token incoming webhooks.</summary>
public sealed class EfIncomingWebhookService(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<IncomingWebhookDto>> ListAsync(Guid administrationSessionId, CancellationToken ct)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await AdministrationStoreAccess.RequireAsync(database, administrationSessionId, Permission.ManageIntegrations,
            clock, ct);
        var hooks = await database.IncomingWebhooks.AsNoTracking().Where(x => !x.Deleted).OrderBy(x => x.CreatedAt)
            .ToArrayAsync(ct);
        var profiles = new Dictionary<Guid, User>();
        foreach (var batch in hooks.Select(webhook => webhook.ProfileId).Distinct().Chunk(128))
            await foreach (var profile in database.Users.AsNoTracking()
                               .Where(user => batch.Contains(user.Id)).AsAsyncEnumerable().WithCancellation(ct))
                profiles.Add(profile.Id, profile);
        var result = hooks.Select(webhook => profiles.TryGetValue(webhook.ProfileId, out var profile)
            ? Map(webhook, profile)
            : throw new InvalidOperationException("The webhook profile was not found.")).ToArray();
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<IncomingWebhookSecretDto> CreateAsync(Guid sessionId, CreateIncomingWebhookRequest request,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Error("InvalidRequest");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var actor = await AdministrationStoreAccess.RequireAsync(database, sessionId, Permission.ManageIntegrations,
            clock, ct);
        await RequireDestinationAsync(actor, request.ChannelId, request.AllowFiles, ct);
        await RequireFreshSecretCommandAsync(actor, request.RequestId, ct);
        if (await database.IncomingWebhooks.CountAsync(x => !x.Deleted, ct) >= 100)
            throw Error("BotResourceQuotaExceeded");
        var id = Guid.NewGuid();
        var secret = Secret();
        var profileId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var webhook = new IncomingWebhook(id, profileId, roleId, request.ChannelId, request.Name, secret,
            request.AllowFiles, request.AllowRichContent, request.AllowMentions, clock.GetUtcNow());
        database.IncomingWebhooks.Add(webhook);
        database.Users.Add(User.CreateWebhook(profileId, webhook.Name, id));
        database.Roles.Add(Role.CreateWebhook(roleId, "WEBHOOK " + id.ToString("N"), webhook.PermissionCap, id));
        database.UserRoles.Add(new UserRole(profileId, roleId));
        SecretReceipt(actor, request.RequestId, webhook.Id);
        SqliteAuditWriter.Append(database, actor, "IncomingWebhookCreated", webhook.Id);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new IncomingWebhookSecretDto(await MapAsync(webhook, ct), TokenEndpoint(id, secret), secret);
    }

    public async Task<IncomingWebhookDto> UpdateAsync(Guid sessionId, Guid id, UpdateIncomingWebhookRequest request,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Error("InvalidRequest");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var actor = await AdministrationStoreAccess.RequireAsync(database, sessionId, Permission.ManageIntegrations,
            clock, ct);
        var webhook = await LockAsync(id, ct);
        var hash = Hash(new { id, request });
        var receipt = await database.BotCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == actor && x.RequestId == request.RequestId, ct);
        if (receipt is not null)
        {
            if (receipt.Operation != "WebhookUpdate" || receipt.PayloadHash != hash) throw Error("BotRequestConflict");
            await tx.CommitAsync(ct);
            return JsonSerializer.Deserialize<IncomingWebhookDto>(receipt.ResponseJson, Json)!;
        }

        if (request.Enabled) await RequireDestinationAsync(actor, webhook.ChannelId, request.AllowFiles, ct);
        webhook.Change(request.Name, request.Enabled, request.AllowFiles, request.AllowRichContent,
            request.AllowMentions, request.ExpectedVersion);
        var profile = await database.Users.SingleAsync(x => x.Id == webhook.ProfileId, ct);
        profile.Rename(webhook.Name);
        var role = await database.Roles.SingleAsync(x => x.Id == webhook.RoleId, ct);
        role.UpdateWebhook(webhook.Id, webhook.PermissionCap);
        var result = Map(webhook, profile);
        database.BotCommandReceipts.Add(new BotCommandReceipt(actor, request.RequestId, "WebhookUpdate", hash,
            JsonSerializer.Serialize(result, Json), clock.GetUtcNow()));
        SqliteAuditWriter.Append(database, actor, "IncomingWebhookUpdated", webhook.Id);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<IncomingWebhookSecretDto> RotateAsync(Guid sessionId, Guid id, BotResourceMutationRequest request,
        CancellationToken ct)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var actor = await AdministrationStoreAccess.RequireAsync(database, sessionId, Permission.ManageIntegrations,
            clock, ct);
        var webhook = await LockAsync(id, ct);
        await RequireDestinationAsync(actor, webhook.ChannelId, webhook.AllowFiles, ct, allowArchived: true);
        await RequireFreshSecretCommandAsync(actor, request.RequestId, ct);
        var secret = Secret();
        webhook.Rotate(secret, request.ExpectedVersion);
        SecretReceipt(actor, request.RequestId, id);
        SqliteAuditWriter.Append(database, actor, "IncomingWebhookCredentialRotated", webhook.Id);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new IncomingWebhookSecretDto(await MapAsync(webhook, ct),
            TokenEndpoint(id, secret), secret);
    }

    public async Task DeleteAsync(Guid sessionId, Guid id, BotResourceMutationRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Error("InvalidRequest");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var actor = await AdministrationStoreAccess.RequireAsync(database, sessionId, Permission.ManageIntegrations,
            clock, ct);
        var webhook = await LockAsync(id, ct);
        var receipt = await database.BotCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == actor && x.RequestId == request.RequestId, ct);
        if (receipt is not null)
        {
            if (receipt.Operation != "WebhookDelete" || receipt.PayloadHash != Hash(new { id, request }))
                throw Error("BotRequestConflict");
            await tx.CommitAsync(ct);
            return;
        }

        webhook.Delete(request.ExpectedVersion);
        database.BotCommandReceipts.Add(new BotCommandReceipt(actor, request.RequestId, "WebhookDelete",
            Hash(new { id, request }), "{}",
            clock.GetUtcNow()));
        SqliteAuditWriter.Append(database, actor, "IncomingWebhookDeleted", id);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Checks credentials before charging the webhook's request budget or entering a write transaction.</summary>
    public async Task<IncomingWebhook> AuthenticateCredentialAsync(Guid id, string token,
        CancellationToken ct)
    {
        if (!IsValidToken(token)) throw Error("WebhookNotFound");
        var webhook = await database.IncomingWebhooks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        return VerifyCredential(webhook, token);
    }

    /// <summary>Returns message fields permitted by this webhook's configuration and current channel access.</summary>
    public async Task<IReadOnlyList<string>> AllowedFieldsAsync(IncomingWebhook webhook, CancellationToken ct)
    {
        if (!await database.Channels.AsNoTracking().AnyAsync(x =>
                x.Id == webhook.ChannelId && x.Type == Type.Text && x.ArchivedAt == null, ct))
            return [];

        var permissions = await authorization.GetEffectiveAsync(webhook.ProfileId, webhook.ChannelId, ct);
        if (!permissions.Has(Permission.ViewChannel | Permission.SendMessages)) return [];

        var fields = new List<string>(5) { "requestId", "content" };
        if (webhook.AllowFiles && permissions.Has(Permission.AttachFiles)) fields.Add("attachmentIds");
        if (webhook.AllowRichContent) fields.Add("message");
        if (webhook.AllowMentions) fields.Add("allowedMentions");
        return fields;
    }

    public static string TokenEndpoint(Guid id, string token) =>
        $"/api/v1/incoming-webhooks/{id:D}/{token}";

    /// <summary>Rechecks the secret in the serializable upload completion transaction.</summary>
    public async Task<IncomingWebhook> AuthenticateFileCompletionAsync(Guid id, string token,
        CancellationToken ct)
    {
        if (!IsValidToken(token)) throw Error("WebhookNotFound");
        // Take the configuration row before the webhook row, in the same order as disable and rotation.
        if (!database.Database.IsSqlite()) await database.ServerSettings.Select(x => x.Id).SingleAsync(ct);
        return await AuthenticateCredentialAsync(id, token, ct);
    }

    /// <summary>Requires the current fixed-channel permissions for webhook file operations.</summary>
    public Task RequireFileAccessAsync(IncomingWebhook webhook, CancellationToken ct)
    {
        return RequireSendDestinationAsync(webhook, files: true, ct);
    }

    public async Task<TextMessageRecord> ExecuteAsync(Guid id, string credential, ExecuteIncomingWebhookRequest request,
        CancellationToken ct)
    {
        if (!IsValidToken(credential)) throw Error("WebhookNotFound");
        if (request.RequestId == Guid.Empty) throw Error("InvalidRequest");
        var attachments = request.Message?.AttachmentIds ?? request.AttachmentIds ?? [];
        MessageAttachmentReader.RequireCount(attachments.Count);
        var hash = Hash(request);
        using var fileLease = attachments.Count == 0 ? null : await Application.Files.FileReferenceGate.EnterAsync(ct);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var webhook = VerifyCredential(await ReadLockedWebhookAsync(id, tracking: false, ct), credential);
        var existing = await database.Messages.AsNoTracking().SingleOrDefaultAsync(
            x => x.AuthorId == webhook.ProfileId && x.ClientMessageId == request.RequestId, ct);
        if (existing is not null)
        {
            await RequireSendDestinationAsync(webhook, attachments.Count > 0, ct);
            if (existing.ChannelId != webhook.ChannelId || existing.OriginalContentHash != hash)
                throw Error("BotRequestConflict");
            if (existing.IsDeleted) throw Error("MessageNotFound");
            var projection =
                await new SqliteTextMessageProjection(database, clock).ProjectAsync(existing, webhook.ProfileId, ct);
            await tx.CommitAsync(ct);
            return projection;
        }

        await database.LockChannelSequenceAsync(webhook.ChannelId, ct);
        var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == webhook.ChannelId, ct);
        if (channel is null || channel.Type != Type.Text || channel.IsArchived)
            throw Error("WebhookDestinationUnavailable");
        await RequireSendPermissionsAsync(webhook, attachments.Count > 0, ct);

        if (request.Message is { } rich)
        {
            if (!webhook.AllowRichContent) throw Error("BotPermissionNotGranted");
            BotContentValidation.Validate(rich, webhook.AllowMentions
                ? [BotPermissions.MessagesSend, BotPermissions.FilesWrite, BotPermissions.MentionsSend]
                : [BotPermissions.MessagesSend, BotPermissions.FilesWrite]);
            if ((rich.Components ?? []).SelectMany(x => x.Components).Any(x => x.Type != "button" || x.Style != "link"))
                throw Error("WebhookInteractionUnsupported");
        }

        var content = request.Message is { } typed ? BotContentValidation.Summary(typed) : request.Content;
        ChannelRuleErrors.Apply(() => Message.ValidateSubmission(content, attachments, null, request.ReplyToMessageId));
        if (request.ReplyToMessageId is not null) throw Error("WebhookReadNotGranted");
        var links = new List<ResolvedMessageAttachment>();
        if (attachments.Count > 0)
        {
            var reader = new MessageAttachmentReader(database);
            var uploads = await reader.ReadUploadSourcesAsync(webhook.ProfileId, attachments, ct, webhook.ChannelId);
            var readyFiles = await reader.ReadReadySourcesAsync(uploads.Values, [], ct);

            foreach (var uploadId in attachments)
            {
                if (!uploads.TryGetValue(uploadId, out var upload)) throw Error("FileSourceUnavailable");
                links.Add(reader.IncludeSource(upload, null, readyFiles, "The webhook upload is unavailable."));
            }
        }

        var referencedImages = (request.Message?.Cards ?? [])
            .SelectMany(x => new[] { x.ImageFileId, x.ThumbnailFileId }).Where(x => x.HasValue).Select(x => x!.Value);
        if (referencedImages.Any(x => links.All(link => link.FileId != x))) throw Error("FileSourceUnavailable");
        var moderation = await new Moderation.EfAutoModAdmission(database, authorization, clock)
            .CheckAsync(webhook.ProfileId, webhook.ChannelId, request.RequestId, content ?? "", hash, false, ct: ct);
        if (moderation.Blocked)
        {
            await database.SaveChannelChangesAsync(ct);
            await tx.CommitAsync(ct);
            moderation.ThrowIfBlocked();
        }

        var now = clock.GetUtcNow();
        var result = new Message(Guid.NewGuid(), webhook.ChannelId, webhook.ProfileId, request.RequestId, hash,
            channel.AdvanceMessageSequence(), content, now, hasAttachments: links.Count > 0,
            useMarkdown: request.Message?.UseMarkdown ?? true);
        if (request.Message is not null) result.AttachWebhookContent(JsonSerializer.Serialize(request.Message, Json));
        result.SetMentions(await BotMentionResolver.ResolveAsync(database, authorization, webhook.ChannelId,
            result.Content, request.Message is { } body ? body.AllowedMentions : request.AllowedMentions,
            webhook.AllowMentions, webhook.AllowMentions, ct));
        database.Messages.Add(result);
        await NewsChatEvents.AppendMessageCreatedAsync(database, result, channel.Type, now, ct);
        database.MessageAttachments.AddRange(links.Select((x, i) =>
            new MessageAttachment(Guid.NewGuid(), result.Id, x.FileId, i, x.DisplayName, x.ContentType)));
        if (moderation.EventId is { } eventId)
            database.AutoModEvents.Local.Single(x => x.Id == eventId).AttachMessage(result.Id);
        await database.SaveChannelChangesAsync(ct);
        var mapped = await new SqliteTextMessageProjection(database, clock).ProjectAsync(result, webhook.ProfileId, ct);
        var eventLog = new EventLog(Guid.NewGuid(), channel.Id, channel.AdvanceEventSequence(),
            EventType.MessageCreated, result.Id, now, now.AddHours(24),
            JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(mapped)));
        database.EventLog.Add(eventLog);
        database.OutboxEntries.Add(new OutboxEntry(eventLog.EventId, now));
        SqliteAuditWriter.Append(database, webhook.ProfileId, "IncomingWebhookExecuted", result.Id);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return mapped;
    }

    private async Task RequireDestinationAsync(Guid actor, Guid id, bool files, CancellationToken ct,
        bool allowArchived = false)
    {
        await RequireTextDestinationAsync(id, ct, allowArchived);
        var required = Permission.ViewChannel | Permission.SendMessages |
                       (files ? Permission.AttachFiles : Permission.None);
        if (!(await authorization.GetEffectiveAsync(actor, id, ct)).Has(required)) throw Error("Forbidden");
    }

    private async Task RequireSendDestinationAsync(IncomingWebhook webhook, bool files, CancellationToken ct)
    {
        await RequireTextDestinationAsync(webhook.ChannelId, ct);
        await RequireSendPermissionsAsync(webhook, files, ct);
    }

    private async Task RequireSendPermissionsAsync(IncomingWebhook webhook, bool files, CancellationToken ct)
    {
        var permissions = await authorization.GetEffectiveAsync(webhook.ProfileId, webhook.ChannelId, ct);
        if (!permissions.Has(Permission.ViewChannel | Permission.SendMessages))
            throw Error("WebhookDestinationUnavailable");
        if (files && (!webhook.AllowFiles || !permissions.Has(Permission.AttachFiles)))
            throw Error("BotPermissionNotGranted");
    }

    private async Task RequireTextDestinationAsync(Guid id, CancellationToken ct, bool allowArchived = false)
    {
        if (!await database.Channels.AnyAsync(x => x.Id == id && x.Type == Type.Text &&
                (allowArchived || x.ArchivedAt == null), ct))
            throw Error("WebhookDestinationUnavailable");
    }

    private async Task<IncomingWebhook> LockAsync(Guid id, CancellationToken ct)
    {
        return await ReadLockedWebhookAsync(id, tracking: true, ct) ?? throw Error("WebhookNotFound");
    }

    private async Task<IncomingWebhook?> ReadLockedWebhookAsync(Guid id, bool tracking, CancellationToken ct)
    {
        // SQLite holds the write gate for this transaction. MariaDB needs a row lock to serialize with revocation.
        if (database.Database.IsSqlite())
        {
            var query = tracking ? database.IncomingWebhooks : database.IncomingWebhooks.AsNoTracking();
            return await query.SingleOrDefaultAsync(x => x.Id == id, ct);
        }

        var locked = database.IncomingWebhooks.FromSql($"SELECT * FROM IncomingWebhooks WHERE Id = {id} FOR UPDATE");
        return (await (tracking ? locked : locked.AsNoTracking()).ToListAsync(ct)).SingleOrDefault();
    }

    private static bool IsValidToken(string? token) =>
        token is { Length: 64 } && token.All(static value =>
            value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static IncomingWebhook VerifyCredential(IncomingWebhook? webhook, string token)
    {
        if (webhook is not { Enabled: true, Deleted: false }) throw Error("WebhookNotFound");
        var supplied = System.Text.Encoding.ASCII.GetBytes(token);
        var expected = System.Text.Encoding.ASCII.GetBytes(webhook.Token);
        return !CryptographicOperations.FixedTimeEquals(supplied, expected) ? throw Error("WebhookNotFound") : webhook;
    }

    private async Task RequireFreshSecretCommandAsync(Guid actor, Guid request, CancellationToken ct)
    {
        if (request == Guid.Empty) throw Error("InvalidRequest");
        if (await database.BotCommandReceipts.AnyAsync(x => x.ActorId == actor && x.RequestId == request, ct))
            throw Error("WebhookSecretAlreadyIssued");
    }

    private void SecretReceipt(Guid actor, Guid request, Guid webhook)
    {
        database.BotCommandReceipts.Add(new BotCommandReceipt(actor,
            request, "WebhookSecretIssued", webhook.ToString("N"), "{}", clock.GetUtcNow()));
    }

    private static string Secret()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
    }

    private static string Hash<T>(T request)
    {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Json)));
    }

    private static TextChannelException Error(string code)
    {
        return new TextChannelException(code, "The webhook operation is unavailable or no longer authorized.");
    }

    private async Task<IncomingWebhookDto> MapAsync(IncomingWebhook x, CancellationToken ct)
    {
        var user = await database.Users.AsNoTracking().SingleAsync(u => u.Id == x.ProfileId, ct);
        return Map(x, user);
    }

    private static IncomingWebhookDto Map(IncomingWebhook x, User user)
    {
        return new IncomingWebhookDto(x.Id, x.ProfileId, x.ChannelId, x.Name, x is { Enabled: true, Deleted: false },
            x.AllowFiles, x.AllowRichContent, x.AllowMentions, x.Version, x.CreatedAt,
            user.AvatarVersion, user.AvatarStorageKey is not null, user.ProfileVersion);
    }
}
