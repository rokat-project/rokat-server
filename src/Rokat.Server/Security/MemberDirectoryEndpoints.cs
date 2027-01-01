using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Persistence;
using ChannelDefaults = Rokat.Domain.Channels.ChannelDefaults;

namespace Rokat.Server.Security;

/// <summary>Serves member directories, administrator participant pages and authenticated desktop heartbeats.</summary>
public static class MemberDirectoryEndpoints
{
    public static void MapMemberDirectoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ProtocolConstants.PresenceHeartbeatPath, HeartbeatAsync);
        endpoints.MapPut("/api/v1/presence", UpdatePresenceAsync);
        endpoints.MapGet(ProtocolConstants.MembersPath, MembersAsync);
        endpoints.MapGet(ProtocolConstants.UserCardPath, CardAsync);
        endpoints.MapGet("/api/v1/admin/participants", AdminParticipantsAsync)
            .WithMetadata(new AdministrationEndpointAccess("adminParticipants"));
    }

    private const int AdminParticipantsPageSize = 20;

    internal static async Task<IResult> AdminParticipantsAsync(HttpContext context, RokatDbContext database,
        int? page, string? search, CancellationToken cancellationToken)
    {
        var pageNumber = page ?? 1;
        if (pageNumber is < 1 or > int.MaxValue / AdminParticipantsPageSize)
            throw new ArgumentException("Invalid participants page.");
        if (search?.Length > 128) throw new ArgumentException("Participant search is too long.");

        var principal = context.Items[typeof(AdministrationPrincipal)] as AdministrationPrincipal
                        ?? throw new SessionRevokedException();
        var canViewJoinSource = AdministrationAccessPolicy.CanOpen("connection",
            (ChannelPermission)principal.Permissions);
        var canViewRoles = AdministrationAccessPolicy.CanOpen("roles", (ChannelPermission)principal.Permissions);
        context.Response.Headers.CacheControl = "no-store";

        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var query = database.Users.AsNoTracking().Where(user =>
            !user.IsAnonymized && user.BotInstallationId == null && user.IncomingWebhookId == null &&
            database.ProfileCredentials.Any(credential => credential.UserId == user.Id));
        Guid? exactId = null;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var nameMatches = database.WhereNameContains(query, user => user.DisplayName, term);
            if (Guid.TryParse(term, out var userId))
            {
                exactId = userId;
                query = query.Where(user => user.Id == userId)
                    .Concat(nameMatches.Where(user => user.Id != userId));
            }
            else query = nameMatches;
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var lastPage = 1 + (Math.Max(1, totalCount) - 1) / AdminParticipantsPageSize;
        pageNumber = Math.Min(pageNumber, lastPage);
        var offset = (pageNumber - 1) * AdminParticipantsPageSize;
        var ordered = exactId is { } id
            ? query.OrderBy(user => user.Id == id ? 0 : 1).ThenByDescending(user => user.JoinedAt)
            : query.OrderByDescending(user => user.JoinedAt);
        var rows = await ordered.ThenBy(user => user.Id)
            .Skip(offset).Take(AdminParticipantsPageSize)
            .Select(user => new
            {
                user.Id,
                user.DisplayName,
                HasAvatar = user.AvatarStorageKey != null,
                user.AvatarVersion,
                user.AvatarCropJson,
                user.JoinedAt,
                IsCreator = canViewRoles && database.ServerSettings.Any(settings => settings.CreatorUserId == user.Id),
                JoinedSourceRecorded = canViewJoinSource && user.JoinedSourceRecorded,
                JoinedConnectionLinkId = canViewJoinSource && user.JoinedSourceRecorded
                    ? user.JoinedConnectionLinkId : null
            }).ToArrayAsync(cancellationToken);
        var roles = canViewRoles && rows.Length > 0
            ? await ReadParticipantRolesAsync(database, [.. rows.Select(row => row.Id)],
                rows.FirstOrDefault(row => row.IsCreator)?.Id, cancellationToken)
            : null;
        await transaction.CommitAsync(cancellationToken);

        var items = rows.Select(row => new AdminParticipantDto(row.Id, row.DisplayName, row.HasAvatar,
            row.AvatarVersion,
            row.AvatarCropJson is null ? null : JsonSerializer.Deserialize<ProfileCropDto>(row.AvatarCropJson),
            row.JoinedAt,
            row.JoinedSourceRecorded, row.JoinedConnectionLinkId)
        {
            HighestRole = roles?.GetValueOrDefault(row.Id)
        }).ToArray();
        return Results.Ok(new AdminParticipantPageDto(items, pageNumber, totalCount, canViewJoinSource));
    }

    /// <summary>Resolves published assignments for one page within the directory read snapshot.</summary>
    private static async Task<Dictionary<Guid, MemberRoleDto?>> ReadParticipantRolesAsync(RokatDbContext database,
        Guid[] userIds, Guid? creatorId, CancellationToken cancellationToken)
    {
        var systemRoles = await database.Roles.AsNoTracking()
            .Where(role => role.Id == ChannelDefaults.CreatorRoleId || role.Id == ChannelDefaults.EveryoneRoleId)
            .Select(role => new MemberRoleDto(role.Id, role.Name, role.Position, role.Color))
            .ToDictionaryAsync(role => role.Id, cancellationToken);
        var assignments = await (from assignment in database.UserRoles.AsNoTracking()
                                 join role in database.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                                 where userIds.Contains(assignment.UserId) && role.IncomingWebhookId == null &&
                                       role.Id != ChannelDefaults.CreatorRoleId && role.Id != ChannelDefaults.EveryoneRoleId
                                 orderby role.Position, role.Name, role.Id
                                 select new
                                 {
                                     assignment.UserId,
                                     Role = new MemberRoleDto(role.Id, role.Name, role.Position, role.Color)
                                 }).ToArrayAsync(cancellationToken);
        var byUser = assignments.ToLookup(item => item.UserId, item => item.Role);
        return userIds.ToDictionary(id => id, id =>
            (id == creatorId ? systemRoles.GetValueOrDefault(ChannelDefaults.CreatorRoleId) : null)
            ?? byUser[id].FirstOrDefault() ?? systemRoles.GetValueOrDefault(ChannelDefaults.EveryoneRoleId));
    }

    private static async Task<IResult> HeartbeatAsync(HttpContext context, ISecurityStore store,
        TimeProvider timeProvider, ProfileActivityRegistry activity, Application.Media.IAfkStore afk,
        PresenceChangeJournal changes, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<PresenceHeartbeatRequest>(cancellationToken);
        ApiProblemResults.SetRequestId(context, request?.RequestId ?? Guid.Empty);
        if (request is null || request.RequestId == Guid.Empty)
            throw new ArgumentException("RequestId is required.");
        var userId = UserId(context);
        if (await store.FindUserAsync(userId, cancellationToken) is not { } user)
            throw new SessionExpiredException();
        var now = timeProvider.GetUtcNow();
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        if (activity.Observe(userId, principal.SessionId, request.IsActive) &&
            user.PresencePreference != PresencePreference.Invisible)
            changes.NotifyProfileActivity(userId);
        await store.RecordUserActivityHeartbeatAsync(userId, now, user.LastSeenAt, cancellationToken);
        var timeoutMinutes = (await afk.ReadSettingsAsync(cancellationToken)).TimeoutMinutes;
        return Results.Ok(new PresenceHeartbeatResponse(now,
            activity.Resolve(userId, user.PresencePreference, now, now, true),
            (PresenceStatus)(int)user.PresencePreference, timeoutMinutes));
    }

    private static async Task<IResult> UpdatePresenceAsync(HttpContext context, RokatDbContext database,
        ISecurityStore security, TimeProvider timeProvider, ProfileActivityRegistry activity,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<UpdatePresenceRequest>(cancellationToken);
        ApiProblemResults.SetRequestId(context, request?.RequestId ?? Guid.Empty);
        if (request is null || request.RequestId == Guid.Empty || !Enum.IsDefined(request.Status) ||
            request.Status == PresenceStatus.Offline)
            throw new ArgumentException("A selectable presence status is required.");

        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        var response = await security.RunInTransactionAsync(async ct =>
        {
            // LockAuthSessionAsync reloads a previously tracked session after taking the mutation lock,
            // so this check sees a revocation committed while request authentication was running.
            var session = await security.LockAuthSessionAsync(principal.UserId, principal.SessionId, ct);
            if (session is null || session.RevokedAt.HasValue) throw new SessionRevokedException();

            var now = timeProvider.GetUtcNow();
            if (!session.IsUsable(now)) throw new SessionExpiredException();

            var user = await database.Users.SingleOrDefaultAsync(user => user.Id == principal.UserId, ct)
                       ?? throw new SessionExpiredException();
            user.SetPresence((PresencePreference)(int)request.Status);
            await security.RecordProfileActivityAsync(user, now, ct);
            return new PresenceHeartbeatResponse(now,
                activity.Resolve(user.Id, user.PresencePreference, now, now, true), request.Status);
        }, cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> MembersAsync(HttpContext context, RokatDbContext database,
        TimeProvider timeProvider, GameActivityRegistry gameActivities, ProfileActivityRegistry activity,
        CancellationToken cancellationToken)
    {
        // Session authorization is server-wide; changing the selected text channel does not filter profiles.
        _ = UserId(context);
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var profiles = await database.Users.AsNoTracking()
            .Where(user =>
                (user.BotInstallationId != null && database.BotInstallations.Any(bot =>
                    bot.Id == user.BotInstallationId && bot.State != Domain.Bots.BotInstallationState.Deleted)) ||
                database.ProfileCredentials.Any(credential => credential.UserId == user.Id))
            .ToArrayAsync(cancellationToken);
        var observedAt = timeProvider.GetUtcNow();
        var onlineBots = await BotPresenceQueries.ActiveProfileIds(database, observedAt)
            .ToArrayAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var users = profiles.Select(user =>
        {
            var presence = user.IsBot
                ? onlineBots.Contains(user.Id) ? PresenceStatus.Online : PresenceStatus.Offline
                : activity.Resolve(user.Id, user.PresencePreference, user.LastSeenAt, now);
            return (User: user, Projection: new MemberDirectoryUser(user.Id, user.DisplayName, presence));
        }).ToArray();
        var avatars = profiles.ToDictionary(user => user.Id);
        var roles = await database.Roles.AsNoTracking().Select(role =>
            new MemberDirectoryRole(role.Id, role.Name, role.Position, role.Color)).ToArrayAsync(cancellationToken);
        var assignments = await database.UserRoles.AsNoTracking().Select(assignment =>
            new MemberDirectoryAssignment(assignment.UserId, assignment.RoleId)).ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var projectionUsers = users.Select(item => item.Projection).ToArray();
        var presenceByUser = users.ToDictionary(item => item.User.Id, item => item.Projection.Presence);
        var groups = MemberDirectoryProjection
            .Build(projectionUsers, roles, assignments)
            .Select(group => new MemberGroupDto(group.RoleId, group.RoleName, group.Position,
                (MemberCardDto[])[.. group.Members.Select(member => ToContract(avatars[member.UserId],
                    presenceByUser[member.UserId],
                    (MemberRoleDto[])[.. member.Roles.Select(role => new MemberRoleDto(role.Id, role.Name, role.Position, role.Color))], gameActivities, false))]))
            .ToArray();
        return Results.Ok(new MemberDirectoryResponse(now.ToUnixTimeMilliseconds(), groups));
    }

    private static async Task<IResult> CardAsync(Guid userId, HttpContext context, RokatDbContext database,
        TimeProvider timeProvider, GameActivityRegistry gameActivities, ProfileActivityRegistry activity,
        CancellationToken cancellationToken)
    {
        var viewer = UserId(context);
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var user = await database.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId &&
            (x.BotInstallationId != null || database.ProfileCredentials.Any(p => p.UserId == x.Id)), cancellationToken);
        if (user is null) return Results.NotFound();
        var roles = await (from role in database.Roles.AsNoTracking()
                           where role.Id == Domain.Channels.ChannelDefaults.EveryoneRoleId ||
                                 database.UserRoles.Any(assignment => assignment.RoleId == role.Id && assignment.UserId == userId)
                           orderby role.Id == Domain.Channels.ChannelDefaults.CreatorRoleId ? 0 : 1, role.Position, role.Id
                           select new MemberRoleDto(role.Id, role.Name, role.Position, role.Color)).ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var botOnline = user.IsBot && await BotPresenceQueries.ActiveProfileIds(database, now)
            .AnyAsync(profileId => profileId == user.Id, cancellationToken);
        return Results.Ok(ToContract(user,
            user.IsBot
                ? botOnline ? PresenceStatus.Online : PresenceStatus.Offline
                : activity.Resolve(user.Id, user.PresencePreference, user.LastSeenAt, now, viewer == user.Id),
            roles, gameActivities));
    }

    private static MemberCardDto ToContract(User user, PresenceStatus presence, IReadOnlyList<MemberRoleDto> roles,
        GameActivityRegistry gameActivities, bool detailed = true)
    {
        return new MemberCardDto(user.Id, user.DisplayName,
            user.AvatarStorageKey is null
                ? null
                : FormattableString.Invariant($"/api/v1/users/{user.Id:D}/avatar?version={user.AvatarVersion}"),
            presence is PresenceStatus.Online or PresenceStatus.Away or PresenceStatus.DoNotDisturb, roles,
            user.CustomStatus, user.AvatarVersion, user.BannerVersion,
            user.BannerStorageKey is null
                ? null
                : FormattableString.Invariant($"/api/v1/users/{user.Id:D}/banner?version={user.BannerVersion}"),
            detailed ? user.AboutMe : null, user.CustomStatus, user.AccentColor,
            detailed ? JsonSerializer.Deserialize<ProfileLinkDto[]>(user.LinksJson) ?? [] : null,
            user.AvatarCropJson is null
                ? null
                : JsonSerializer.Deserialize<ProfileCropDto>(user.AvatarCropJson),
            user.BannerCropJson is null
                ? null
                : JsonSerializer.Deserialize<ProfileCropDto>(user.BannerCropJson),
            user.JoinedAt, user.LastVisibleSeenAt, user.ProfileVersion,
            presence is PresenceStatus.Online or PresenceStatus.Away or PresenceStatus.DoNotDisturb
                ? gameActivities.Get(user.Id)
                : null,
            presence, user.IsBot);
    }

    private static Guid UserId(HttpContext context)
    {
        return Guid.TryParse(context.User.FindFirstValue(AccessCredentials.UserIdClaim), out var id) && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("Authenticated user is required.");
    }
}
