using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using DPermission = Rokat.Domain.Channels.ChannelPermission;
using DType = Rokat.Domain.Channels.ChannelType;

namespace Rokat.Infrastructure.Bots;

/// <summary>Coordinates finite, consented machine resource operations with current authorization and durable mutation receipts.</summary>
public sealed partial class EfBotResourceService(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider clock,
    IBotChannelDeletionNotifier deletionNotifier)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<BotInstallation> AuthorizeAsync(BotPrincipal actor, string scope, Guid? channelId,
        string? action, CancellationToken ct)
    {
        return BotResourceAccess.RequireAsync(database, actor, scope, channelId, action, clock, ct);
    }

    public async Task<IReadOnlyList<ChannelSummary>> ChannelsAsync(BotPrincipal actor, CancellationToken ct)
    {
        var installation = await AuthorizeAsync(actor, "", null, null, ct);
        var candidates = await database.Channels.AsNoTracking()
            .Where(x => !x.TemporaryOwnerId.HasValue && x.Type != DType.ForumPost)
            .OrderBy(x => x.Position).ThenBy(x => x.Id).ToArrayAsync(ct);
        if (candidates.Length == 0) return [];

        var grantedChannelIds = (JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? []).ToHashSet();
        var grantedCandidates = candidates.Where(channel => grantedChannelIds.Contains(channel.Id)).ToArray();
        if (grantedCandidates.Length == 0) return [];

        var announcementChannelId = await database.NewsChannelSettings.AsNoTracking()
            .Where(setting => setting.Id == 1).Select(setting => setting.ChannelId).SingleOrDefaultAsync(ct);
        var batch = await authorization.GetEffectiveBatchAsync([actor.UserId], (Guid[])[.. grantedCandidates.Select(x => x.Id)],
            ct);
        return (List<ChannelSummary>)[.. from channel in grantedCandidates
            let permissions = batch.GetEffective(actor.UserId, channel.Id)
            where permissions.Has(DPermission.ViewChannel)
            select Channel(channel, permissions.Permissions, channel.Id == announcementChannelId)];
    }

    public Task<ChannelSummary> CreateChannelAsync(BotPrincipal actor, BotChannelCreateRequest request,
        CancellationToken ct)
    {
        return MutateAsync(actor, request.RequestId, "channels.manage", null, "channels.create", request,
            async installation =>
            {
                if (!Enum.TryParse<DType>(request.Type, false, out var type) || type == DType.ForumPost ||
                    type is not (DType.Text or DType.Voice or DType.Forum or DType.Category))
                    throw Error("BotChannelTypeNotGranted");
                await RequireParentAsync(installation, request.ParentId, ct);
                await new AdministrationProtection(database).RequireServerPermissionAsync(actor.UserId,
                    DPermission.ManageChannels, ct);
                var parent = await LockParentAsync(request.ParentId, ct);
                var channel = ChannelRuleErrors.Apply(() =>
                    new Channel(Guid.NewGuid(), type, request.Name, request.Position, parent));
                database.Channels.Add(channel);
                var trackedInstallation = await database.BotInstallations.SingleAsync(x => x.Id == installation.Id, ct);
                trackedInstallation.IncludeCreatedChannel(channel.Id);
                if (type == DType.Forum) database.ForumSettings.Add(new ForumSettings(channel.Id));
                database.BotCreatedResources.Add(new BotCreatedResource(actor.InstallationId, channel.Id, "Channel",
                    clock.GetUtcNow()));
                SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
                return Channel(channel, DPermission.None);
            }, ct);
    }

    public Task<ChannelSummary> EditChannelAsync(BotPrincipal actor, Guid id, BotChannelEditRequest request,
        CancellationToken ct)
    {
        return MutateAsync(actor, request.RequestId, "channels.manage", id, "channels.edit", request,
            async installation =>
            {
                var channel = await RequireChannelAsync(actor, id, request.ExpectedVersion, ct);
                if (channel.ParentId != request.ParentId) await RequireParentAsync(installation, request.ParentId, ct);

                var parent = await LockParentAsync(request.ParentId, ct);
                ChannelRuleErrors.Apply(() => channel.UpdateDetails(request.Name, request.Position, parent));
                return await AppendChannelChangeAsync(actor, channel, ct);
            }, ct);
    }

    public Task<ChannelSummary> ArchiveChannelAsync(BotPrincipal actor, Guid id, BotChannelArchiveRequest request,
        CancellationToken ct)
    {
        return MutateAsync(actor, request.RequestId, "channels.manage", id,
            request.Archived ? "channels.archive" : "channels.restore", request,
            async _ =>
            {
                var channel = await RequireChannelAsync(actor, id, request.ExpectedVersion, ct);
                var children = await database.Channels.AnyAsync(x => x.ParentId == id, ct);
                ChannelRuleErrors.Apply(() => channel.ChangeArchive(request.Archived, children, clock.GetUtcNow()));
                return await AppendChannelChangeAsync(actor, channel, ct);
            }, ct);
    }

    public Task<ChannelSettingsDto> SetChannelSettingsAsync(BotPrincipal actor, Guid id,
        BotChannelSettingsRequest request, CancellationToken ct)
    {
        return MutateAsync(actor, request.RequestId, "channels.manage", id, "channels.settings", request, async _ =>
        {
            var channel = await RequireChannelAsync(actor, id, request.ExpectedVersion, ct);
            if (channel.Type != DType.Voice || channel.IsAfk) throw Error("InvalidRequest");
            ChannelRuleErrors.Apply(() =>
                channel.ConfigureVoiceSettings(request.MaximumParticipants, request.MicrophoneBitrateKbps));
            SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
            return new ChannelSettingsDto(id, channel.Version, (Rokat.Contracts.Channels.ChannelType)channel.Type,
                channel.IsArchived, Rokat.Contracts.Channels.ChannelPermission.None, channel.MaxParticipants,
                channel.MicrophoneBitrateKbps);
        }, ct);
    }

    public Task<object> SetOverwriteAsync(BotPrincipal actor, Guid id, BotChannelOverwriteRequest request,
        CancellationToken ct)
    {
        return MutateAsync<object>(actor, request.RequestId, "channels.manage", id, "channels.overwrites", request,
            async _ =>
            {
                await RequireChannelAsync(actor, id, null, ct);
                var role = await database.Roles.SingleOrDefaultAsync(x => x.Id == request.RoleId, ct) ??
                           throw Error("RoleNotFound");
                if (role.IncomingWebhookId.HasValue || role.Id == ChannelDefaults.CreatorRoleId ||
                    ((DPermission)(request.Allow | request.Deny) & BotResourceGrantPolicy.ProtectedPermissions) != 0)
                    throw Error("BotRoleNotGranted");
                PermissionEvaluator.ValidateOverwriteMask(
                    (DPermission)(request.Allow | request.Deny));
                var overwrite =
                    await database.ChannelRoleOverwrites.SingleOrDefaultAsync(
                        x => x.ChannelId == id && x.RoleId == role.Id, ct);
                if (overwrite is null && request.ExpectedVersion != 0 ||
                    overwrite is not null && overwrite.Version != request.ExpectedVersion)
                    throw Error("PermissionRevisionConflict");
                if (request.Delete)
                {
                    if (overwrite is not null) database.ChannelRoleOverwrites.Remove(overwrite);
                }
                else if (overwrite is null)
                {
                    database.ChannelRoleOverwrites.Add(new ChannelRoleOverwrite(id, role.Id, (DPermission)request.Allow,
                        (DPermission)request.Deny));
                }
                else
                {
                    overwrite.Update((DPermission)request.Allow, (DPermission)request.Deny);
                }

                var channel = await database.Channels.SingleAsync(x => x.Id == id, ct);
                SqliteChannelEventWriter.AppendPermissionChanged(database, channel);
                return new
                {
                    ChannelId = id,
                    request.RoleId,
                    request.Allow,
                    request.Deny,
                    Version = overwrite?.Version ?? 1,
                    request.Delete
                };
            }, ct);
    }

    public async Task<IReadOnlyList<BotRoleDefinitionDto>> RolesAsync(BotPrincipal actor, CancellationToken ct)
    {
        var installation = await AuthorizeAsync(actor, "roles.assign", null, null, ct);
        var selected = JsonSerializer.Deserialize<Guid[]>(installation.ManageableRoleIdsJson) ?? [];
        return await database.Roles.AsNoTracking().Where(x =>
                selected.Contains(x.Id) && x.IncomingWebhookId == null && x.Id != ChannelDefaults.CreatorRoleId)
            .OrderBy(x => x.Position).ThenBy(x => x.Id).Select(x =>
                new BotRoleDefinitionDto(x.Id, x.Name, (long)x.PermissionMask, x.Version, x.Position, x.Color))
            .ToArrayAsync(ct);
    }

    public Task<object> AssignRoleAsync(BotPrincipal actor, BotRoleAssignmentRequest request, CancellationToken ct)
    {
        return MutateAsync<object>(actor, request.RequestId, "roles.assign", null,
            request.Assigned ? "roles.assign" : "roles.remove", request, async installation =>
            {
                await RequireRoleAsync(installation, request.RoleId, ct);
                if (request.UserId == actor.UserId ||
                    !await database.Users.AnyAsync(
                        x => x.Id == request.UserId && x.BotInstallationId == null && !x.IsAnonymized, ct))
                    throw Error("BotTargetNotGranted");
                await new AdministrationProtection(database).RequireAssignmentAsync(actor.UserId, request.UserId,
                    request.RoleId, ct);
                var assignment =
                    await database.UserRoles.SingleOrDefaultAsync(
                        x => x.UserId == request.UserId && x.RoleId == request.RoleId, ct);
                var changed = request.Assigned == (assignment is null);
                switch (request.Assigned, assignment)
                {
                    case (true, null):
                        database.UserRoles.Add(new UserRole(request.UserId, request.RoleId));
                        break;
                    case (false, not null):
                        database.UserRoles.Remove(assignment);
                        break;
                }
                if (changed) await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, ct);
                return new { request.UserId, request.RoleId, request.Assigned };
            }, ct, lockTargetUserId: request.UserId);
    }

    public async Task<BotResourcePageDto<BotMemberDto>> MembersAsync(BotPrincipal actor, string? cursor, int limit,
        CancellationToken ct)
    {
        await AuthorizeAsync(actor, "members.read", null, null, ct);
        var after = ParseCursor(cursor, actor.InstallationId, "members");
        var pageSize = Math.Clamp(limit, 1, 100);
        var rows = await database.Users.AsNoTracking()
            .Where(x => !x.IsAnonymized && (after == Guid.Empty || x.Id.CompareTo(after) > 0))
            .OrderBy(x => x.Id).Take(pageSize + 1)
            .Select(x => new { x.Id, x.DisplayName, x.ProfileVersion, x.AboutMe, x.CustomStatus })
            .ToArrayAsync(ct);
        var ids = rows.Take(pageSize).Select(x => x.Id).ToArray();
        var rolesByUser = (await database.UserRoles.AsNoTracking()
                .Where(x => ids.Contains(x.UserId)).ToArrayAsync(ct))
            .ToLookup(x => x.UserId, x => x.RoleId);
        var members = rows.Take(pageSize).Select(x => new BotMemberDto(x.Id, x.DisplayName,
            (Guid[])[.. rolesByUser[x.Id]], x.ProfileVersion, x.AboutMe, x.CustomStatus)).ToArray();
        var next = rows.Length > pageSize ? Cursor(actor.InstallationId, "members", ids[^1]) : null;
        return new BotResourcePageDto<BotMemberDto>(members, next);
    }

    private async Task<T> MutateAsync<T>(BotPrincipal actor, Guid requestId, string scope, Guid? target, string action,
        object payload, Func<BotInstallation, Task<T>> execute, CancellationToken ct,
        Guid? lockTargetUserId = null)
    {
        if (requestId == Guid.Empty) throw Error("InvalidRequest");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        // Do not interleave a parent move with a role change that writes every channel.
        if (!database.Database.IsSqlite() && payload is BotRoleAssignmentRequest or BotChannelEditRequest { ParentId: not null })
            await AdministrationStoreAccess.LockSettingsAsync(database, ct);
        if (lockTargetUserId is { } userId)
            await SessionMutationAccess.LockUsersAsync(database, [actor.UserId, userId], ct);
        var installation = action == "channels.delete" && target is { } deletedChannel
            ? await BotResourceAccess.RequireDeletionAsync(database, actor, deletedChannel, clock, ct)
            : await AuthorizeAsync(actor, scope, target, action, ct);
        var fingerprint =
            Convert.ToHexString(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { action, target, payload }, Json)));
        var receipt = await database.BotResourceReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.InstallationId == actor.InstallationId && x.RequestId == requestId, ct);
        if (receipt is not null)
        {
            if (receipt.Fingerprint != fingerprint) throw Error("BotRequestConflict");
            await tx.CommitAsync(ct);
            return JsonSerializer.Deserialize<T>(receipt.ResultJson, Json)!;
        }

        var result = await execute(installation);
        database.BotResourceReceipts.Add(new BotResourceReceipt(actor.InstallationId, requestId, fingerprint,
            JsonSerializer.Serialize(result, Json), clock.GetUtcNow()));
        SqliteAuditWriter.Append(database, actor.UserId, "BotResource:" + action, target ?? actor.InstallationId);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<Channel> RequireChannelAsync(BotPrincipal actor, Guid id, long? version,
        CancellationToken ct)
    {
        await database.LockChannelSequenceAsync(id, ct);
        await new AdministrationProtection(database).RequireChannelManagementAsync(actor.UserId, id, ct);
        var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == id, ct) ??
                      throw Error("ChannelNotFound");
        if (channel.IsAfk || channel.IsTemporary || channel.Type == DType.ForumPost) throw Error("Forbidden");
        if (version is { } expected && expected != channel.Version) throw Error("Conflict");
        return channel;
    }

    private async Task RequireRoleAsync(BotInstallation installation, Guid id, CancellationToken ct)
    {
        var role = await database.Roles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ??
                   throw Error("RoleNotFound");
        var selected = JsonSerializer.Deserialize<Guid[]>(installation.ManageableRoleIdsJson) ?? [];
        if (!selected.Contains(id) || role.IncomingWebhookId.HasValue ||
            id == ChannelDefaults.CreatorRoleId || id == ChannelDefaults.EveryoneRoleId ||
            (role.PermissionMask & BotResourceGrantPolicy.ProtectedPermissions) != 0) throw Error("BotRoleNotGranted");
    }

    private async Task<Channel?> LockParentAsync(Guid? id, CancellationToken ct)
    {
        if (id is null) return null;
        await database.LockChannelSequenceAsync(id.Value, ct);
        return await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
               ?? throw Error("ChannelNotFound");
    }

    private async Task RequireParentAsync(BotInstallation installation, Guid? id, CancellationToken ct)
    {
        if (id is { } parent && !await BotResourceAccess.ChannelAllowedAsync(database, installation, parent, ct))
            throw Error("BotParentNotGranted");
    }

    private async Task<ChannelSummary> AppendChannelChangeAsync(BotPrincipal actor, Channel channel, CancellationToken ct)
    {
        var isAnnouncement = await SqliteChannelEventWriter.IsAnnouncementChannelAsync(database, channel, ct);
        SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged, isAnnouncement);
        var permissions = await authorization.GetEffectiveAsync(actor.UserId, channel.Id, ct);
        return Channel(channel, permissions.Permissions, isAnnouncement);
    }

    private static ChannelSummary Channel(Channel value, DPermission permissions, bool isAnnouncement = false)
    {
        return new ChannelSummary(value.Id,
            value.Name,
            (Rokat.Contracts.Channels.ChannelType)value.Type, value.ParentId, value.Position, value.IsArchived, value.Version,
            permissions.HasFlag(DPermission.ViewChannel), permissions.HasFlag(DPermission.SendMessages),
            value.MaxParticipants,
            value.MicrophoneBitrateKbps, (Rokat.Contracts.Channels.ChannelPermission)permissions,
            IsAnnouncement: isAnnouncement, IconKey: value.IconKey);
    }

    private static string Cursor(Guid installation, string kind, Guid id)
    {
        return Convert.ToBase64String(
            JsonSerializer.SerializeToUtf8Bytes(new[] { installation.ToString("N"), kind, id.ToString("N") }));
    }

    private static Guid ParseCursor(string? cursor, Guid installation, string kind)
    {
        if (cursor is null) return Guid.Empty;
        try
        {
            if (cursor.Length > 512) throw Error("InvalidRequest");
            var value = JsonSerializer.Deserialize<string[]>(Convert.FromBase64String(cursor));
            if (value is not { Length: 3 } || value[0] != installation.ToString("N") || value[1] != kind ||
                !Guid.TryParseExact(value[2], "N", out var id)) throw Error("InvalidRequest");
            return id;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            throw Error("InvalidRequest");
        }
    }

    private static TextChannelException Error(string code)
    {
        return new TextChannelException(code,
            "The bot resource operation is unavailable or outside its current grant.");
    }
}
