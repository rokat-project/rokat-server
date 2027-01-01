using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Channels;

/// <summary>Publishes verified bounded emoji through the existing file store and rechecks profile and context access before serving bytes.</summary>
public sealed class SqliteServerEmojiStore(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    IFileBlobStore blobs,
    TimeProvider? clock = null,
    IFileUploadAdmission? uploadAdmission = null) : IServerEmojiStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ServerEmojiCatalogDto> ListAsync(Guid userId, CancellationToken ct)
    {
        if (!await authorization.UserExistsAsync(userId, ct))
            throw new TextChannelException("Forbidden", "A profile is required.");
        var rows = await database.ServerEmojis.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Id).ToArrayAsync(ct);
        return new ServerEmojiCatalogDto((ServerEmojiDto[])[.. rows.Select(Map)]);
    }

    public async Task<ServerEmojiDto> UploadAsync(SessionPrincipal actor, UploadServerEmojiRequest request,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Content is not
            { Length: > 0 and <= ServerEmojiLimits.MaximumUploadBytes })
            throw new TextChannelException("InvalidRequest", "Emoji content must contain at most 256 KiB.");
        ChannelRuleErrors.Apply(() => ServerEmoji.ValidateName(request.Name));
        await RequireManagementAsync(actor.UserId, ct);
        var fingerprint =
            Convert.ToHexString(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { request.Name, request.Content })));
        var replay = await database.ServerEmojis.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == request.RequestId, ct);
        if (replay is not null)
        {
            await using var check = await database.BeginChannelMutationAsync(ct);
            await SessionMutationAccess.RequireAsync(database, actor, _clock, ct);
            await RequireManagementAsync(actor.UserId, ct);
            if (replay.AddedBy != actor.UserId || replay.Fingerprint != fingerprint)
                throw new TextChannelException("Conflict", "The emoji command identity was already used.");
            await check.CommitAsync(ct);
            return Map(replay);
        }

        if (uploadAdmission is not null) await uploadAdmission.RequireNewUploadAsync(ct);
        var image = await AvatarFileStorage.PrepareEmojiAsync(request.Content, ct);
        var fileId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();
        await blobs.ReserveAsync(reservationId, image.Content.Length, ct);
        try
        {
            await using var content = new MemoryStream(image.Content, false);
            await using var prepared =
                await blobs.PrepareAsync(fileId, reservationId, content, image.Content.Length, ct);
            using (await FileReferenceGate.EnterAsync(ct))
            await using (var pending = await database.BeginChannelMutationAsync(ct))
            {
                await SessionMutationAccess.RequireAsync(database, actor, _clock, ct);
                await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
                await RequireManagementAsync(actor.UserId, ct);
                var file = new FileObject(fileId, FileStorageKey.FromFileId(fileId), image.Content.Length,
                    "pending", actor.UserId, _clock.GetUtcNow());
                file.MarkCompleting();
                database.FileObjects.Add(file);
                await database.SaveChannelChangesAsync(ct);
                await pending.CommitAsync(ct);
            }

            var stored = await prepared.CommitAsync(ct);
            using (await FileReferenceGate.EnterAsync(ct))
            await using (var transaction = await database.BeginChannelMutationAsync(ct))
            {
                await SessionMutationAccess.RequireAsync(database, actor, _clock, ct);
                await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
                await RequireManagementAsync(actor.UserId, ct);
                var accepted = await database.ServerEmojis.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == request.RequestId, ct);
                if (accepted is not null)
                {
                    if (accepted.AddedBy != actor.UserId || accepted.Fingerprint != fingerprint)
                        throw new TextChannelException("Conflict", "The emoji command identity was already used.");
                    await transaction.CommitAsync(ct);
                    return Map(accepted);
                }

                var activeName = request.Name.ToUpperInvariant();
                if (await database.ServerEmojis.AnyAsync(x => x.ActiveName == activeName, ct))
                    throw new TextChannelException("Conflict", "An emoji with that name already exists.");
                var file = await database.FileObjects.SingleAsync(x => x.FileId == fileId, ct);
                await database.Entry(file).ReloadAsync(ct);
                file.RecordStored(stored.StorageKey, stored.Size, stored.Sha256);
                file.MarkPreviewUnavailable(GeneratedFilePreview.Version);
                var emoji = new ServerEmoji(request.RequestId, fileId, actor.UserId, request.Name, image.ContentType,
                    stored.Size, image.Width, image.Height, image.Animated, fingerprint);
                database.ServerEmojis.Add(emoji);
                SqliteAuditWriter.Append(database, actor.UserId, "ServerEmojiAdded", emoji.Id);
                await database.SaveChannelChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Map(emoji);
            }
        }
        finally
        {
            await blobs.ReleaseReservationAsync(reservationId, CancellationToken.None);
        }
    }

    public async Task<ServerEmojiDto> RenameAsync(SessionPrincipal actor, Guid id, RenameServerEmojiRequest request,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty)
            throw new TextChannelException("InvalidRequest", "A command identity is required.");
        ChannelRuleErrors.Apply(() => ServerEmoji.ValidateName(request.Name));
        // Upload and deletion hold this same gate while claiming or releasing an active name.
        using var lease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, _clock, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        await RequireManagementAsync(actor.UserId, ct);
        var emoji = await database.ServerEmojis.SingleOrDefaultAsync(x => x.Id == id, ct)
                    ?? throw new TextChannelException("FileNotFound", "The emoji was not found.");
        var hash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { Operation = "RenameEmoji", id, request.Name, request.ExpectedVersion })));
        var receipt = await database.ForumCommandReceipts.SingleOrDefaultAsync(
            x => x.ActorId == actor.UserId && x.RequestId == request.RequestId, ct);
        if (receipt is not null && receipt.Fingerprint != hash)
            throw new TextChannelException("Conflict", "The command identity was already used.");
        if (receipt is null)
        {
            if (await database.ServerEmojis.AnyAsync(x => x.Id != id && x.ActiveName == request.Name.ToUpperInvariant(), ct))
                throw new TextChannelException("Conflict", "An emoji with that name already exists.");
            ChannelRuleErrors.Apply(() => emoji.Rename(request.Name, request.ExpectedVersion));
            database.ForumCommandReceipts.Add(new ForumCommandReceipt(actor.UserId, request.RequestId, Guid.Empty, id,
                hash, _clock.GetUtcNow()));
            SqliteAuditWriter.Append(database, actor.UserId, "ServerEmojiRenamed", emoji.Id);
        }
        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Map(emoji);
    }

    public async Task<ServerEmojiDto> DeleteAsync(SessionPrincipal actor, Guid id, DeleteServerEmojiRequest request,
        CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty)
            throw new TextChannelException("InvalidRequest", "A command identity is required.");
        using var lease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, _clock, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        await RequireManagementAsync(actor.UserId, ct);
        var emoji = await database.ServerEmojis.SingleOrDefaultAsync(x => x.Id == id, ct)
                    ?? throw new TextChannelException("FileNotFound", "The emoji was not found.");
        var hash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { Operation = "DeleteEmoji", id, request.ExpectedVersion })));
        var receipt =
            await database.ForumCommandReceipts.SingleOrDefaultAsync(
                x => x.ActorId == actor.UserId && x.RequestId == request.RequestId, ct);
        if (receipt is not null && receipt.Fingerprint != hash)
            throw new TextChannelException("Conflict", "The command identity was already used.");
        if (receipt is null)
        {
            await ServerEmojiRemoval.ApplyAsync(database, emoji, request.ExpectedVersion, _clock.GetUtcNow(), ct);

            database.ForumCommandReceipts.Add(new ForumCommandReceipt(actor.UserId, request.RequestId, Guid.Empty, id,
                hash,
                _clock.GetUtcNow()));
            SqliteAuditWriter.Append(database, actor.UserId, "ServerEmojiDeleted", emoji.Id);
        }

        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Map(emoji);
    }

    public async Task<ServerEmojiContent> ReadAsync(Guid userId, Guid id, Guid? channelId, CancellationToken ct)
    {
        await RequireContextAsync(userId, channelId, ct);
        var emoji = await database.ServerEmojis.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct)
                    ?? throw new TextChannelException("FileNotFound", "The emoji is unavailable.");
        var file = await database.FileObjects.AsNoTracking()
                       .SingleOrDefaultAsync(x => x.FileId == emoji.FileId && x.State == FileObjectState.Ready, ct)
                   ?? throw new TextChannelException("FileNotFound", "The emoji is unavailable.");
        await using var stream = await blobs.OpenReadAsync(file.StorageKey, ct);
        var content = new byte[checked((int)emoji.Size)];
        await stream.ReadExactlyAsync(content, ct);
        if (await stream.ReadAsync(new byte[1], ct) != 0)
            throw new TextChannelException("FileNotFound", "The emoji is unavailable.");
        await RequireContextAsync(userId, channelId, ct);
        if (!await database.ServerEmojis.AsNoTracking().AnyAsync(x => x.Id == id && x.DeletedAt == null, ct))
            throw new TextChannelException("FileNotFound", "The emoji is unavailable.");
        return new ServerEmojiContent(content, emoji.ContentType);
    }

    private async Task RequireManagementAsync(Guid userId, CancellationToken ct)
    {
        if ((await authorization.GetServerPermissionsAsync(userId, ct) & Permission.ManageServerAppearance) == 0)
            throw new TextChannelException("Forbidden", "Managing server appearance is required.");
    }

    private async Task RequireContextAsync(Guid userId, Guid? channelId, CancellationToken ct)
    {
        if (!await authorization.UserExistsAsync(userId, ct))
            throw new TextChannelException("Forbidden", "A profile is required.");
        if (!channelId.HasValue) return;
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct);
        if (channel is null || !(await authorization.GetEffectiveAsync(userId, channelId.Value, ct)).Has(
                Permission.ViewChannel |
                (channel.Type is ChannelType.Forum
                    or ChannelType.ForumPost
                    ? Permission.ReadForumHistory
                    : Permission.None)))
            throw new TextChannelException("Forbidden", "The emoji context is unavailable.");
    }

    private static ServerEmojiDto Map(ServerEmoji x)
    {
        return new ServerEmojiDto(x.Id, x.Name, x.FileId ?? Guid.Empty, x.ContentType, x.Size,
            x.Width,
            x.Height, x.IsAnimated, x.Version, x.DeletedAt);
    }
}
