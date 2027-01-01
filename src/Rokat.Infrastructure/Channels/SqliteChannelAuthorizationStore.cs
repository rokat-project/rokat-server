using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Computes current permissions from one batch of users, roles, channel ancestors and overwrites.</summary>
public sealed class SqliteChannelAuthorizationStore(RokatDbContext database) : IChannelAuthorizationStore
{
    private const int BatchSize = 128;

    public async Task<ChannelPermissionBatch> GetEffectiveBatchAsync(IReadOnlyCollection<Guid> userIds,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(channelIds);
        return await GetEffectiveBatchCoreAsync(userIds, channelIds, null, cancellationToken);
    }

    public async Task<ChannelPermissionBatch> GetBootstrapPermissionBatchAsync(Guid userId,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channelIds);
        return await GetEffectiveBatchCoreAsync([userId], channelIds, null, cancellationToken,
            includeEveryonePermissions: true);
    }

    public async Task<ChannelPermissionBatch> GetEffectiveBatchAsync(
        IReadOnlyCollection<(Guid UserId, Guid ChannelId)> pairs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        var requestedPairs = pairs.Where(pair => pair.UserId != Guid.Empty && pair.ChannelId != Guid.Empty)
            .ToHashSet();
        if (requestedPairs.Count == 0)
            return new ChannelPermissionBatch(new Dictionary<Guid, ChannelPermission>(),
                new Dictionary<(Guid, Guid), EffectiveChannelPermissions>());

        return await GetEffectiveBatchCoreAsync((Guid[])[.. requestedPairs.Select(pair => pair.UserId).Distinct()],
            (Guid[])[.. requestedPairs.Select(pair => pair.ChannelId).Distinct()], requestedPairs,
            cancellationToken);
    }

    private async Task<ChannelPermissionBatch> GetEffectiveBatchCoreAsync(IReadOnlyCollection<Guid> userIds,
        IReadOnlyCollection<Guid> channelIds, IReadOnlySet<(Guid UserId, Guid ChannelId)>? requestedPairs,
        CancellationToken cancellationToken, bool includeEveryonePermissions = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var serverPermissions = new Dictionary<Guid, ChannelPermission>();
        var channelPermissions = new Dictionary<(Guid, Guid), EffectiveChannelPermissions>();
        var rolesByUser = new Dictionary<Guid, List<Guid>>();
        var roleIds = new HashSet<Guid>();
        var botUsers = new HashSet<Guid>();
        var webhookUsers = new HashSet<Guid>();
        foreach (var batch in userIds.Where(x => x != Guid.Empty).Distinct().Chunk(BatchSize))
        {
            var memberships = await (from user in database.Users.AsNoTracking()
                                     where Enumerable.Contains(batch, user.Id) && !user.IsAnonymized
                                     join membership in database.UserRoles.AsNoTracking() on user.Id equals membership.UserId into assigned
                                     from membership in assigned.DefaultIfEmpty()
                                     select new
                                     {
                                         UserId = user.Id,
                                         RoleId = (Guid?)membership.RoleId,
                                         user.BotInstallationId,
                                         user.IncomingWebhookId
                                     }).ToListAsync(cancellationToken);
            foreach (var membership in memberships)
            {
                if (!rolesByUser.TryGetValue(membership.UserId, out var assigned))
                {
                    assigned = [];
                    rolesByUser.Add(membership.UserId, assigned);
                    if (membership.BotInstallationId.HasValue) botUsers.Add(membership.UserId);
                    if (membership.IncomingWebhookId.HasValue) webhookUsers.Add(membership.UserId);
                }

                // UserRoles has a composite key. Everyone is applied separately, even if explicitly assigned.
                if (membership.RoleId is not { } roleId || roleId == ChannelDefaults.EveryoneRoleId) continue;
                roleIds.Add(roleId);
                assigned.Add(roleId);
            }
        }

        if (rolesByUser.Count == 0) return new ChannelPermissionBatch(serverPermissions, channelPermissions);
        var botGrants = await LoadBotGrantsAsync(botUsers, cancellationToken);
        var webhookGrants = await LoadWebhookGrantsAsync(webhookUsers, cancellationToken);

        var creatorId = await database.ServerSettings.AsNoTracking().Select(x => x.CreatorUserId)
            .SingleOrDefaultAsync(cancellationToken);
        roleIds.Add(ChannelDefaults.EveryoneRoleId);
        var rolePermissions = new Dictionary<Guid, ChannelPermission>();
        foreach (var batch in roleIds.Chunk(BatchSize))
        {
            var roles = await database.Roles.AsNoTracking().Where(x => Enumerable.Contains(batch, x.Id))
                .Select(x => new { x.Id, x.PermissionMask }).ToListAsync(cancellationToken);
            foreach (var role in roles) rolePermissions[role.Id] = role.PermissionMask;
        }

        var hasEveryone = rolePermissions.TryGetValue(ChannelDefaults.EveryoneRoleId, out var everyoneRole);
        var grants = new List<ChannelPermission>();
        foreach (var (userId, assigned) in rolesByUser)
        {
            grants.Clear();
            foreach (var roleId in assigned)
                if (rolePermissions.TryGetValue(roleId, out var grant)) grants.Add(grant);
            if (hasEveryone) grants.Add(everyoneRole);
            serverPermissions[userId] = PermissionEvaluator.EvaluateServer(grants, userId == creatorId);
            if (botGrants.TryGetValue(userId, out var bot)) serverPermissions[userId] = bot.Cap;
            if (webhookGrants.TryGetValue(userId, out var hook)) serverPermissions[userId] &= hook.Cap;
        }

        var everyoneServerPermissions = includeEveryonePermissions
            ? PermissionEvaluator.EvaluateServer(hasEveryone ? [everyoneRole] : [], false)
            : (ChannelPermission?)null;
        var channels = await LoadChannelsAsync(channelIds, cancellationToken);
        if (channels.Count == 0)
            return new ChannelPermissionBatch(serverPermissions, channelPermissions, creatorId,
                everyoneServerPermissions);

        var channelsByUser = requestedPairs is null
            ? null
            : RequiredChannelsByUser(rolesByUser.Keys, requestedPairs, channels);

        var permissionChannelIds = channelsByUser is null
            ? channels.Keys
            : channelsByUser.Values.SelectMany(ids => ids).Distinct();

        var overwrites = new List<OverwriteRow>();
        foreach (var channelBatch in permissionChannelIds.Chunk(BatchSize))
            foreach (var roleBatch in roleIds.Chunk(BatchSize))
                overwrites.AddRange(await database.ChannelRoleOverwrites.AsNoTracking()
                    .Where(x => Enumerable.Contains(channelBatch, x.ChannelId) && Enumerable.Contains(roleBatch, x.RoleId))
                    .Select(x => new OverwriteRow(x.ChannelId, x.RoleId, x.AllowMask, x.DenyMask))
                    .ToListAsync(cancellationToken));
        var overwritesByRole = overwrites.ToLookup(x => x.RoleId);
        var everyoneByChannel = overwritesByRole[ChannelDefaults.EveryoneRoleId]
            .ToDictionary(x => x.ChannelId);
        foreach (var (userId, assigned) in rolesByUser)
        {
            var masks = new Dictionary<Guid, (ChannelPermission Allow, ChannelPermission Deny)>();
            foreach (var roleId in assigned)
                foreach (var overwrite in overwritesByRole[roleId])
                {
                    var current = masks.GetValueOrDefault(overwrite.ChannelId);
                    masks[overwrite.ChannelId] = (current.Allow | overwrite.Allow, current.Deny | overwrite.Deny);
                }

            // Memoization is limited to this operation; no permission survives a later read or mutation.
            var evaluating = new HashSet<Guid>();
            IEnumerable<Guid> requiredChannels = channelsByUser is null ? channels.Keys : channelsByUser[userId];
            foreach (var channelId in requiredChannels) Evaluate(channelId);
            continue;

            EffectiveChannelPermissions Evaluate(Guid channelId)
            {
                if (channelPermissions.TryGetValue((userId, channelId), out var cached)) return cached;
                if (!channels.TryGetValue(channelId, out var channel) || !evaluating.Add(channelId))
                    return new EffectiveChannelPermissions(ChannelPermission.None);

                var requiredReadPermissions = ChannelPermission.ViewChannel;
                if (channel.Type is ChannelType.Forum or ChannelType.ForumPost)
                    requiredReadPermissions |= ChannelPermission.ReadForumHistory;
                var everyone = everyoneByChannel.GetValueOrDefault(channelId);

                var result = new EffectiveChannelPermissions(Resolve(channel, everyone), requiredReadPermissions)
                {
                    CommonDeniedPermissions = everyone?.Deny ?? ChannelPermission.None
                };
                evaluating.Remove(channelId);
                channelPermissions[(userId, channelId)] = result;
                return result;
            }

            ChannelPermission Resolve(ChannelPermissionRow channel, OverwriteRow? everyone)
            {
                if (botGrants.TryGetValue(userId, out var bot))
                {
                    var granted = bot.Channels.Contains(channel.Id) ||
                                  (channel is { Type: ChannelType.ForumPost, ParentId: { } inheritedScope } &&
                                   bot.Channels.Contains(inheritedScope));
                    return granted ? bot.Cap : ChannelPermission.None;
                }

                ChannelPermission effective;
                if (channel is { Type: ChannelType.ForumPost, ParentId: { } parentForum })
                {
                    var inherited = Evaluate(parentForum);
                    effective = inherited.Has(ChannelPermission.ReadForumHistory)
                        ? inherited.Permissions
                        : inherited.Permissions & ~ChannelPermission.ViewChannel;
                }
                else if (userId == creatorId)
                {
                    effective = PermissionEvaluator.RestrictAfk(channel.IsAfk, ChannelDefaults.CreatorPermissions);
                }
                else
                {
                    var parent = channel is { Type: ChannelType.Forum, ParentId: { } categoryId }
                        ? Evaluate(categoryId)
                        : null;
                    var roleMasks = masks.GetValueOrDefault(channel.Id);
                    var channelBaseline = PermissionEvaluator.Evaluate(parent?.Permissions ?? serverPermissions[userId],
                        everyone?.Allow ?? ChannelPermission.None, everyone?.Deny ?? ChannelPermission.None);
                    effective = PermissionEvaluator.GrantTemporaryOwner(channel.TemporaryOwnerId == userId,
                        PermissionEvaluator.RestrictAfk(channel.IsAfk,
                            PermissionEvaluator.Evaluate(channelBaseline, roleMasks.Allow, roleMasks.Deny)));
                    if (parent is not null && !parent.Has(ChannelPermission.ViewChannel))
                        effective &= ~ChannelPermission.ViewChannel;
                }

                if (webhookGrants.TryGetValue(userId, out var hook))
                    return hook.ChannelId == channel.Id ? effective & hook.Cap : ChannelPermission.None;
                return effective;
            }
        }

        var everyoneChannelPermissions = everyoneServerPermissions is { } baseline
            ? EvaluateEveryoneChannelPermissions(channels, everyoneByChannel, baseline)
            : null;
        return CreatePermissionBatch(serverPermissions, channelPermissions, creatorId, requestedPairs,
            everyoneServerPermissions, everyoneChannelPermissions);
    }

    private async Task<Dictionary<Guid, (ChannelPermission Cap, HashSet<Guid> Channels)>> LoadBotGrantsAsync(
        IEnumerable<Guid> botUsers, CancellationToken cancellationToken)
    {
        var grants = new Dictionary<Guid, (ChannelPermission, HashSet<Guid>)>();
        foreach (var batch in botUsers.Chunk(BatchSize))
        {
            var bots = await (from user in database.Users.AsNoTracking()
                              where Enumerable.Contains(batch, user.Id) && user.BotInstallationId != null
                              join installation in database.BotInstallations.AsNoTracking()
                                  on user.BotInstallationId equals installation.Id
                              select new
                              {
                                  user.Id,
                                  installation.State,
                                  installation.PermissionCap,
                                  installation.ChannelsJson
                              }).ToArrayAsync(cancellationToken);
            foreach (var bot in bots)
            {
                var permitted = (JsonSerializer.Deserialize<Guid[]>(bot.ChannelsJson) ?? []).ToHashSet();
                var cap = bot.State == BotInstallationState.Active
                    ? (ChannelPermission)bot.PermissionCap
                    : ChannelPermission.None;
                grants.Add(bot.Id, (cap, permitted));
            }

            // A missing installation must never fall back to human roles.
            foreach (var id in batch)
                if (!grants.ContainsKey(id)) grants.Add(id, (ChannelPermission.None, []));
        }

        return grants;
    }

    private async Task<Dictionary<Guid, (Guid ChannelId, ChannelPermission Cap)>> LoadWebhookGrantsAsync(
        IEnumerable<Guid> webhookUsers, CancellationToken cancellationToken)
    {
        var grants = new Dictionary<Guid, (Guid, ChannelPermission)>();
        foreach (var batch in webhookUsers.Chunk(BatchSize))
        {
            var hooks = await (from user in database.Users.AsNoTracking()
                               where Enumerable.Contains(batch, user.Id) && user.IncomingWebhookId != null
                               join webhook in database.IncomingWebhooks.AsNoTracking()
                                   on user.IncomingWebhookId equals webhook.Id
                               select webhook).ToArrayAsync(cancellationToken);
            foreach (var webhook in hooks)
                grants[webhook.ProfileId] = (webhook.ChannelId, webhook.PermissionCap);
            foreach (var id in batch) grants.TryAdd(id, (Guid.Empty, ChannelPermission.None));
        }

        return grants;
    }

    private static Dictionary<Guid, HashSet<Guid>> RequiredChannelsByUser(IEnumerable<Guid> users,
        IReadOnlySet<(Guid UserId, Guid ChannelId)> requestedPairs,
        IReadOnlyDictionary<Guid, ChannelPermissionRow> channels)
    {
        var result = users.ToDictionary(userId => userId, _ => new HashSet<Guid>());
        foreach (var (userId, channelId) in requestedPairs)
        {
            if (!result.TryGetValue(userId, out var required)) continue;
            var current = channelId;
            while (channels.TryGetValue(current, out var channel) && required.Add(current))
            {
                if (channel.Type is not (ChannelType.Forum or ChannelType.ForumPost) ||
                    channel.ParentId is not { } parent) break;
                current = parent;
            }
        }

        return result;
    }

    private static Dictionary<Guid, ChannelPermission> EvaluateEveryoneChannelPermissions(
        IReadOnlyDictionary<Guid, ChannelPermissionRow> channels,
        IReadOnlyDictionary<Guid, OverwriteRow> overwritesByChannel,
        ChannelPermission everyoneServerPermissions)
    {
        var results = new Dictionary<Guid, ChannelPermission>();
        var evaluating = new HashSet<Guid>();
        foreach (var channelId in channels.Keys) Evaluate(channelId);
        return results;

        ChannelPermission Evaluate(Guid channelId)
        {
            if (results.TryGetValue(channelId, out var cached)) return cached;
            if (!channels.TryGetValue(channelId, out var channel) || !evaluating.Add(channelId))
                return ChannelPermission.None;

            ChannelPermission permissions;
            if (channel is { Type: ChannelType.ForumPost, ParentId: { } forumId })
            {
                permissions = Evaluate(forumId);
                if ((permissions & ChannelPermission.ReadForumHistory) == 0)
                    permissions &= ~ChannelPermission.ViewChannel;
            }
            else
            {
                var parentPermissions = channel is { Type: ChannelType.Forum, ParentId: { } categoryId }
                    ? Evaluate(categoryId)
                    : (ChannelPermission?)null;
                var overwrite = overwritesByChannel.GetValueOrDefault(channelId);
                permissions = PermissionEvaluator.RestrictAfk(channel.IsAfk,
                    PermissionEvaluator.Evaluate(parentPermissions ?? everyoneServerPermissions,
                        overwrite?.Allow ?? ChannelPermission.None,
                        overwrite?.Deny ?? ChannelPermission.None));
                if (parentPermissions is { } parent && !parent.HasFlag(ChannelPermission.ViewChannel))
                    permissions &= ~ChannelPermission.ViewChannel;
            }

            evaluating.Remove(channelId);
            results[channelId] = permissions;
            return permissions;
        }
    }

    private static ChannelPermissionBatch CreatePermissionBatch(
        IReadOnlyDictionary<Guid, ChannelPermission> serverPermissions,
        IReadOnlyDictionary<(Guid, Guid), EffectiveChannelPermissions> channelPermissions, Guid? creatorId,
        IReadOnlySet<(Guid UserId, Guid ChannelId)>? requestedPairs,
        ChannelPermission? everyoneServerPermissions = null,
        IReadOnlyDictionary<Guid, ChannelPermission>? everyoneChannelPermissions = null)
    {
        if (requestedPairs is null)
            return new ChannelPermissionBatch(serverPermissions, channelPermissions, creatorId,
                everyoneServerPermissions, everyoneChannelPermissions);
        var visible = channelPermissions.Where(pair => requestedPairs.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return new ChannelPermissionBatch(serverPermissions, visible, creatorId,
            everyoneServerPermissions, everyoneChannelPermissions);
    }

    /// <summary>Loads requested channel facts and their permission ancestors in bounded batches.</summary>
    private async Task<Dictionary<Guid, ChannelPermissionRow>> LoadChannelsAsync(IReadOnlyCollection<Guid> channelIds,
        CancellationToken cancellationToken)
    {
        var channels = new Dictionary<Guid, ChannelPermissionRow>();
        var visited = new HashSet<Guid>();
        var pending = channelIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        while (pending.Length > 0)
        {
            visited.UnionWith(pending);
            var parents = new HashSet<Guid>();
            foreach (var batch in pending.Chunk(BatchSize))
            {
                var rows = await database.Channels.AsNoTracking().Where(x => Enumerable.Contains(batch, x.Id))
                    .Select(x => new ChannelPermissionRow(x.Id, x.Type, x.ParentId, x.IsAfk, x.TemporaryOwnerId))
                    .ToArrayAsync(cancellationToken);
                foreach (var row in rows)
                {
                    channels[row.Id] = row;
                    if (row.Type is ChannelType.Forum or ChannelType.ForumPost && row.ParentId is { } parent)
                        parents.Add(parent);
                }
            }

            pending = [.. parents.Where(id => !visited.Contains(id))];
        }

        return channels;
    }

    private sealed record OverwriteRow(Guid ChannelId, Guid RoleId, ChannelPermission Allow, ChannelPermission Deny);

    private sealed record ChannelPermissionRow(
        Guid Id,
        ChannelType Type,
        Guid? ParentId,
        bool IsAfk,
        Guid? TemporaryOwnerId);

    public async Task<EffectiveChannelPermissions> GetEffectiveAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return (await GetEffectiveBatchAsync([userId], [channelId], cancellationToken)).GetEffective(userId, channelId);
    }

    public Task<bool> IsTemporaryRoomOwnerAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return database.Channels.AsNoTracking()
            .AnyAsync(channel => channel.Id == channelId && channel.TemporaryOwnerId == userId, cancellationToken);
    }

    public async Task<ChannelPermission> GetServerPermissionsAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        return (await GetEffectiveBatchAsync([userId], [], cancellationToken)).GetServerPermissions(userId);
    }

    public Task<bool> UserExistsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return database.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken);
    }

    public Task<string?> GetDisplayNameAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return database.Users.AsNoTracking().Where(x => x.Id == userId).Select(x => (string?)x.DisplayName)
            .SingleOrDefaultAsync(cancellationToken);
    }
}
