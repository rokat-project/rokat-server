using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Bots;

/// <summary>Resolves declared entity selectors against the current human and installation channel intersection.</summary>
public sealed partial class EfBotInteractionService
{
    private sealed record SelectionCandidate(Guid Id, string Name, bool IsBot = false, Guid? ParentId = null,
        ChannelType? ChannelType = null);

    public async Task<BotSelectionPageDto> QuerySelectionsAsync(SessionPrincipal actor,
        BotSelectionQueryRequest request, CancellationToken ct = default)
    {
        RequireHuman(actor);
        if (request.InstallationId == Guid.Empty || request.ChannelId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.FieldKey) || request.FieldKey.Length > 32 ||
            !BotNativeInputValidation.IsResource(request.Kind) ||
            request.Query is null || request.Query.Length > BotSelectionQueryRequest.MaximumQueryLength ||
            request.Offset is < 0 or > 1000000 || request.Limit is < 1 or > 25 ||
            (request.CommandKey is null ? 0 : 1) + (request.InteractionId.HasValue ? 1 : 0) +
            (request.SourceId.HasValue ? 1 : 0) != 1)
            throw Error("InvalidRequest", "The native selector query is invalid.");
        var installation = await database.BotInstallations.AsNoTracking()
                               .SingleOrDefaultAsync(
                                   x => x.Id == request.InstallationId && x.State == BotInstallationState.Active, ct)
                           ?? throw Error("BotUnavailable", "The bot installation is unavailable.");
        await RequireHumanChannelAsync(actor.UserId, request.ChannelId, ct);
        await RequireInstallationChannelAsync(installation, request.ChannelId, Permissions(installation), false, ct);
        var filter = await RequireSelectionDefinitionAsync(actor.UserId, installation, request, ct);
        var result = new List<BotSelectionOptionDto>();
        var cursor = request.Offset;
        var hasMore = false;
        // Scan bounded chunks so hidden resources cannot make a selector query unbounded.
        for (var scanned = 0; scanned < 512;)
        {
            var pageSize = Math.Min(64, 512 - scanned);
            var candidates = await ReadSelectionCandidatesAsync(request.Kind, request.Query, cursor, pageSize, ct);
            if (candidates.Length == 0)
            {
                hasMore = false;
                break;
            }

            var options = await ResolveSelectionPageAsync(actor.UserId, installation, request.ChannelId,
                request.Kind, candidates, filter, ct);
            for (var index = 0; index < candidates.Length; index++)
            {
                var option = options[index];
                if (option is not null && result.Count == request.Limit)
                {
                    hasMore = true;
                    return new BotSelectionPageDto(result, hasMore, cursor);
                }

                cursor++;
                scanned++;
                if (option is not null) result.Add(option);
            }

            hasMore = candidates.Length == pageSize;
            if (!hasMore) break;
        }

        return new BotSelectionPageDto(result, hasMore, cursor);
    }

    private Task<SelectionCandidate[]> ReadSelectionCandidatesAsync(string kind, string query, int offset, int limit,
        CancellationToken ct)
    {
        return kind switch
        {
            "user" => database.WhereNameContains(database.Users.AsNoTracking()
                    .Where(x => !x.IsAnonymized), x => x.DisplayName, query)
                .OrderBy(x => x.DisplayName).ThenBy(x => x.Id).Skip(offset).Take(limit)
                .Select(x => new SelectionCandidate(x.Id, x.DisplayName,
                    x.BotInstallationId.HasValue || x.IncomingWebhookId.HasValue)).ToArrayAsync(ct),
            "role" => database.WhereNameContains(database.Roles.AsNoTracking()
                    .Where(x => x.IncomingWebhookId == null), x => x.Name, query)
                .OrderBy(x => x.Name).ThenBy(x => x.Id).Skip(offset).Take(limit)
                .Select(x => new SelectionCandidate(x.Id, x.Name)).ToArrayAsync(ct),
            _ => database.WhereNameContains(database.Channels.AsNoTracking(), x => x.Name, query)
                .OrderBy(x => x.Name).ThenBy(x => x.Id).Skip(offset).Take(limit)
                .Select(x => new SelectionCandidate(x.Id, x.Name, false, x.ParentId,
                    x.Type)).ToArrayAsync(ct)
        };
    }

    private async Task<BotSelectionOptionDto?[]> ResolveSelectionPageAsync(Guid userId,
        BotInstallation installation, Guid channelId, string kind, SelectionCandidate[] candidates,
        BotSelectionFilterDto? filter, CancellationToken ct)
    {
        var candidateIds = candidates.Select(x => x.Id).ToArray();
        var effectivePermissions = new Dictionary<Guid, Permission>();
        var installationChannelIds = kind == "channel"
            ? (JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? []).ToHashSet()
            : null;
        var permissionCandidateIds = kind switch
        {
            "user" => candidates.Where(candidate =>
                    (filter?.AllowedIds is null || filter.AllowedIds.Contains(candidate.Id)) &&
                    (filter?.ExcludeBots != true || !candidate.IsBot))
                .Select(candidate => candidate.Id).Distinct().ToArray(),
            "channel" => candidates.Where(candidate =>
                    (filter?.AllowedIds is null || filter.AllowedIds.Contains(candidate.Id)) &&
                    (filter?.ChannelTypes is null || filter.ChannelTypes.Contains(
                        (Rokat.Contracts.Channels.ChannelType)candidate.ChannelType!.Value)) &&
                    (installationChannelIds!.Contains(candidate.Id) ||
                     candidate is { ChannelType: ChannelType.ForumPost, ParentId: { } forumId } &&
                     installationChannelIds.Contains(forumId)))
                .Select(candidate => candidate.Id).Distinct().ToArray(),
            _ => []
        };
        switch (kind)
        {
            case "user":
                {
                    if (permissionCandidateIds.Length > 0)
                    {
                        var permissions = await authorization.GetEffectiveBatchAsync(permissionCandidateIds, [channelId], ct);
                        foreach (var id in permissionCandidateIds)
                            effectivePermissions[id] = permissions.GetEffective(id, channelId).Permissions;
                    }
                }
                break;
            case "channel":
                {
                    if (permissionCandidateIds.Length > 0)
                    {
                        var permissions = await authorization.GetEffectiveBatchAsync([userId, installation.BotProfileId],
                            permissionCandidateIds, ct);
                        foreach (var id in permissionCandidateIds)
                            effectivePermissions[id] = permissions.GetEffective(userId, id)
                                                           .Has(Permission.ViewChannel) &&
                                                       permissions.GetEffective(installation.BotProfileId, id)
                                                           .Has(Permission.ViewChannel)
                            ? Permission.ViewChannel
                            : Permission.None;
                    }
                }
                break;
        }

        HashSet<Guid>? usersWithMatchingRole = null;
        if (kind == "user" && filter?.RoleIds is { Count: > 0 } roleIds)
        {
            usersWithMatchingRole = [.. await database.UserRoles.AsNoTracking()
                    .Where(x => candidateIds.Contains(x.UserId) && roleIds.Contains(x.RoleId))
                    .Select(x => x.UserId).Distinct().ToArrayAsync(ct)];
        }

        var manageableRoleIds = kind == "role"
            ? JsonSerializer.Deserialize<Guid[]>(installation.ManageableRoleIdsJson)?.ToHashSet() ?? []
            : null;

        var result = new BotSelectionOptionDto?[candidates.Length];
        for (var index = 0; index < candidates.Length; index++)
        {
            var candidate = candidates[index];
            if (candidate.Id == Guid.Empty || filter?.AllowedIds is { } allowedIds && !allowedIds.Contains(candidate.Id))
                continue;

            switch (kind)
            {
                case "user":
                    {
                        if (filter?.ExcludeBots == true && candidate.IsBot ||
                            (effectivePermissions.GetValueOrDefault(candidate.Id) & Permission.ViewChannel) == Permission.None ||
                            usersWithMatchingRole is not null && !usersWithMatchingRole.Contains(candidate.Id))
                            continue;
                        result[index] = new BotSelectionOptionDto(candidate.Id, candidate.Name, kind, IsBot: candidate.IsBot);
                        continue;
                    }
                case "role":
                    {
                        if (!manageableRoleIds!.Contains(candidate.Id) ||
                            filter?.RoleIds is { } roleFilter && !roleFilter.Contains(candidate.Id))
                            continue;
                        result[index] = new BotSelectionOptionDto(candidate.Id, candidate.Name, kind);
                        continue;
                    }
            }

            var channelType = candidate.ChannelType!.Value;
            var installationAllowsChannel = installationChannelIds!.Contains(candidate.Id) ||
                                            channelType == ChannelType.ForumPost &&
                                            candidate.ParentId is { } forumId && installationChannelIds.Contains(forumId);
            if (!installationAllowsChannel ||
                (effectivePermissions.GetValueOrDefault(candidate.Id) & Permission.ViewChannel) == Permission.None ||
                filter?.ChannelTypes is { } channelTypes &&
                !channelTypes.Contains((Rokat.Contracts.Channels.ChannelType)channelType))
                continue;
            result[index] = new BotSelectionOptionDto(candidate.Id, candidate.Name, kind,
                (Rokat.Contracts.Channels.ChannelType)channelType);
        }

        return result;
    }

    private async Task<BotSelectionFilterDto?> RequireSelectionDefinitionAsync(Guid userId,
        BotInstallation installation, BotSelectionQueryRequest request, CancellationToken ct)
    {
        if (request.CommandKey is { } key)
        {
            var parameter = Manifest(installation).Commands.SingleOrDefault(x => x.Key == key)?.Parameters
                ?.SingleOrDefault(x => x.Name == request.FieldKey);
            if (parameter is null || parameter.Type != request.Kind)
                throw Error("BotSelectionUnavailable", "This command has no matching entity selector.");
            return parameter.SelectionFilter;
        }

        if (request.InteractionId is { } id)
        {
            var interaction = await database.BotInteractions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id &&
                                  x.UserId == userId &&
                                  x.InstallationId == installation.Id && x.ChannelId == request.ChannelId &&
                                  x.State == BotInteractionState.WaitingForInput && x.ExpiresAt > clock.GetUtcNow(), ct)
                              ?? throw Error("BotInteractionNotWaiting", "The form is no longer waiting for input.");
            if (!await IsStillAuthorizedAsync(interaction, installation, ct))
                throw Error("BotInteractionCancelled", "The form lost authorization.");
            var field = _privateMessages.Presentation(id, interaction.Version, clock.GetUtcNow())?.Form?.Fields
                .SingleOrDefault(x => x.Key == request.FieldKey);
            if (field is null || field.Type != request.Kind)
                throw Error("BotSelectionUnavailable", "This form has no matching entity selector.");
            return field.SelectionFilter;
        }

        var source = _privateMessages.Find(request.SourceId!.Value, clock.GetUtcNow())?.Result ??
                     await database.BotInteractionResults.AsNoTracking()
                         .SingleOrDefaultAsync(x => x.Id == request.SourceId && x.InstallationId == installation.Id,
                             ct);
        if (source is null || source.InstallationId != installation.Id || source.ChannelId != request.ChannelId ||
            source.Deleted ||
            (!source.IsPublic && source.UserId != userId) ||
            (!source.IsPublic &&
             !await database.BotInteractions.AnyAsync(
                 x => x.Id == source.InteractionId && x.ExpiresAt > clock.GetUtcNow(), ct)) ||
            (source.PublicMessageId is { } messageId &&
             !await database.Messages.AnyAsync(x => x.Id == messageId && !x.IsDeleted, ct)))
            throw Error("BotComponentUnavailable", "The selector source is unavailable.");
        var content = JsonSerializer.Deserialize<BotMessageContentDto>(source.MessageJson, Json)!;
        var component = content.Components?.SelectMany(x => x.Components)
            .SingleOrDefault(x => x.ComponentKey == request.FieldKey);
        if (component is null || component.Type != request.Kind + "_select" || component.Disabled ||
            component.ExpiresAt <= clock.GetUtcNow() ||
            content.ExpiresAt <= clock.GetUtcNow())
            throw Error("BotSelectionUnavailable", "The selector is unavailable.");
        return component.SelectionFilter;
    }

    private async Task<BotSelectionOptionDto?> SelectionOptionAsync(Guid userId, BotInstallation installation,
        Guid channelId,
        string kind, Guid id, BotSelectionFilterDto? filter, CancellationToken ct)
    {
        if (id == Guid.Empty || (filter?.AllowedIds is { } allowed && !allowed.Contains(id))) return null;
        switch (kind)
        {
            case "user":
                {
                    var user = await database.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsAnonymized, ct);
                    if (user is null || (filter?.ExcludeBots == true &&
                                         (user.BotInstallationId.HasValue || user.IncomingWebhookId.HasValue)) ||
                        !(await authorization.GetEffectiveAsync(id, channelId, ct)).Has(Permission.ViewChannel)) return null;
                    if (filter?.RoleIds is { Count: > 0 } roleIds && !await database.UserRoles.AsNoTracking()
                            .AnyAsync(x => x.UserId == id && roleIds.Contains(x.RoleId), ct)) return null;
                    return new BotSelectionOptionDto(id, user.DisplayName, kind,
                        IsBot: user.BotInstallationId.HasValue || user.IncomingWebhookId.HasValue);
                }
            case "role":
                {
                    var chosen = JsonSerializer.Deserialize<Guid[]>(installation.ManageableRoleIdsJson) ?? [];
                    if (!chosen.Contains(id) || (filter?.RoleIds is { } ids && !ids.Contains(id))) return null;
                    var role = await database.Roles.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == id && x.IncomingWebhookId == null, ct);
                    return role is null ? null : new BotSelectionOptionDto(id, role.Name, kind);
                }
        }

        if (kind != "channel" || !await BotResourceAccess.ChannelAllowedAsync(database, installation, id, ct))
            return null;
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (channel is null || (filter?.ChannelTypes is { } types &&
                                !types.Contains((Rokat.Contracts.Channels.ChannelType)channel.Type)) ||
            !(await authorization.GetEffectiveAsync(userId, id, ct)).Has(Permission.ViewChannel) ||
            !(await authorization.GetEffectiveAsync(installation.BotProfileId, id, ct)).Has(Permission.ViewChannel))
            return null;
        return new BotSelectionOptionDto(id, channel.Name, kind,
            (Rokat.Contracts.Channels.ChannelType)channel.Type);
    }

    private async Task<IReadOnlyList<BotSelectionOptionDto>> ResolveSelectionsAsync(Guid userId,
        BotInstallation installation, Guid channelId,
        string kind, IEnumerable<JsonElement> values, BotSelectionFilterDto? filter, CancellationToken ct)
    {
        var ids = values.Select(BotNativeInputValidation.GuidValue).ToArray();
        if (ids.Length > 25 || ids.Distinct().Count() != ids.Length) throw BotNativeInputValidation.Invalid();
        var result = new List<BotSelectionOptionDto>();
        foreach (var id in ids)
            result.Add(await SelectionOptionAsync(userId, installation, channelId, kind, id, filter, ct)
                       ?? throw Error("BotSelectionUnavailable",
                           "A selected entity is no longer available to this user and bot."));
        return result;
    }
}
