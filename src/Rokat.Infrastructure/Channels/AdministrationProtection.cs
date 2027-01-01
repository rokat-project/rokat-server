using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Protects administrators and the creator across moderation, content and role mutations.</summary>
public sealed class AdministrationProtection(RokatDbContext database)
{
    private readonly SqliteChannelAuthorizationStore _authorization = new(database);

    /// <summary>Rechecks the profile's server grant inside the mutation transaction.</summary>
    public async Task RequireServerPermissionAsync(Guid actorId, ChannelPermission required,
        CancellationToken ct = default)
    {
        if (await IsCreatorAsync(actorId, ct)) return;
        var permissions = await _authorization.GetServerPermissionsAsync(actorId, ct);
        if ((permissions & required) != required)
            throw new TextChannelException("Forbidden", "The requested server operation is not permitted.");
    }

    public async Task RequireChannelManagementAsync(Guid actorId, Guid channelId, CancellationToken ct = default)
    {
        if (await IsCreatorAsync(actorId, ct)) return;
        var permissions = await _authorization.GetEffectiveAsync(actorId, channelId, ct);
        if (!permissions.Has(ChannelPermission.ManageChannels) && !permissions.Has(ChannelPermission.ManageChannel))
            throw new TextChannelException("Forbidden", "Channel management permission is required.");
    }

    public async Task RequireAccessManagementAsync(Guid actorId, Guid channelId, CancellationToken ct = default)
    {
        if (await IsCreatorAsync(actorId, ct)) return;
        await new ChannelAuthorizationService(_authorization)
            .RequireAccessManagementAsync(actorId, channelId, ct);
    }

    private async Task<bool> IsCreatorAsync(Guid actorId, CancellationToken ct = default)
    {
        return await database.ServerSettings.AsNoTracking().AnyAsync(x => x.CreatorUserId == actorId, ct);
    }

    public async Task<bool> CanActAsync(Guid actorId, Guid targetId,
        CancellationToken ct = default)
    {
        if (await IsBotAsync(targetId, ct)) return false;
        var access = await _authorization.GetEffectiveBatchAsync([actorId, targetId], [], ct);
        var creatorId = await ResolveCreatorAsync(access, ct);
        return CanAct(access, creatorId, actorId, targetId, content: false);
    }

    public Task RequireAsync(Guid actorId, Guid targetId, bool content = false,
        CancellationToken ct = default)
    {
        return RequireAllAsync(actorId, [targetId], content, ct);
    }

    /// <summary>Checks every affected profile using fresh facts shared only within the caller's operation.</summary>
    public async Task RequireAllAsync(Guid actorId, IReadOnlyCollection<Guid> targetIds, bool content = false,
        CancellationToken ct = default)
    {
        if (targetIds.Count == 0) return;
        if (!content && await database.Users.AsNoTracking()
                .AnyAsync(x => targetIds.Contains(x.Id) && x.BotInstallationId != null, ct))
            throw BotTarget();
        var access = await _authorization.GetEffectiveBatchAsync([.. targetIds, actorId], [], ct);
        var creatorId = await ResolveCreatorAsync(access, ct);
        if (targetIds.Any(targetId => !CanAct(access, creatorId, actorId, targetId, content)))
            throw new TextChannelException("Forbidden", "This member is protected from this action.");
    }

    private async Task RequireHumanTargetAsync(Guid targetId, CancellationToken ct = default)
    {
        if (await IsBotAsync(targetId, ct)) throw BotTarget();
    }

    private Task<bool> IsBotAsync(Guid targetId, CancellationToken ct)
    {
        return database.Users.AsNoTracking().AnyAsync(x => x.Id == targetId && x.BotInstallationId != null, ct);
    }

    private static TextChannelException BotTarget()
    {
        return new TextChannelException("BotManagedByIntegration",
            "Bots can only be administered through their integration.");
    }

    private async Task<Guid?> ResolveCreatorAsync(ChannelPermissionBatch access, CancellationToken ct)
    {
        // A batch with no existing profiles has no creator metadata; preserve identity-based protection there.
        return access.CreatorId ?? await database.ServerSettings.AsNoTracking().Select(x => x.CreatorUserId)
            .SingleOrDefaultAsync(ct);
    }

    private static bool CanAct(ChannelPermissionBatch access, Guid? creatorId, Guid actorId, Guid targetId,
        bool content)
    {
        return AdministrationPolicy.CanAct(actorId == creatorId, access.GetServerPermissions(actorId),
            targetId == creatorId, access.GetServerPermissions(targetId), actorId == targetId, content);
    }

    public async Task RequireRoleChangeAsync(Guid actorId, Guid? roleId, ChannelPermission permissions,
        CancellationToken ct = default)
    {
        // Reject missing grants before loading role participants; creators need no target protection checks.
        var actorAccess = await _authorization.GetEffectiveBatchAsync([actorId], [], ct);
        var actorIsCreator = actorId == actorAccess.CreatorId;
        var actorPermissions = actorAccess.GetServerPermissions(actorId);
        if (!actorIsCreator)
        {
            if (!actorPermissions.HasFlag(ChannelPermission.ManageRoles))
                throw new TextChannelException("Forbidden", "The requested server operation is not permitted.");
            if (roleId == ChannelDefaults.CreatorRoleId)
                throw new TextChannelException("Forbidden", "Only the creator may manage the creator role.");
        }
        var current = roleId is { } id
            ? await database.Roles.AsNoTracking().Where(x => x.Id == id).Select(x => x.PermissionMask)
                .SingleOrDefaultAsync(ct)
            : ChannelPermission.None;
        if (!AdministrationPolicy.CanManagePrivilegedRole(actorIsCreator, current, permissions))
            throw new TextChannelException("Forbidden", "Only the creator may manage this permission or its roles.");
        if (actorIsCreator) return;
        if (roleId is null) return;
        var users = roleId == ChannelDefaults.EveryoneRoleId
            ? await database.Users.AsNoTracking().Select(x => x.Id).ToArrayAsync(ct)
            : await database.UserRoles.AsNoTracking().Where(x => x.RoleId == roleId)
                .Select(x => x.UserId).ToArrayAsync(ct);
        // These facts live only within the caller's role mutation transaction.
        var targets = await _authorization.GetEffectiveBatchAsync(
            [.. users.Where(userId => userId != actorId && userId != actorAccess.CreatorId)], [], ct);
        // The creator's effective permissions come from their identity, independently of ordinary roles.
        if (users.Any(userId => userId != actorAccess.CreatorId && !AdministrationPolicy.CanAct(
                actorIsCreator, actorPermissions, false,
                userId == actorId ? actorPermissions : targets.GetServerPermissions(userId), actorId == userId, false)))
            throw new TextChannelException("Forbidden", "This member is protected from this action.");
        // Granting administrative status through an existing role must use the same boundary as assignment.
        if (users.Any(userId => userId != actorAccess.CreatorId) &&
            !AdministrationPolicy.CanGrantAdministration(actorIsCreator, actorPermissions, permissions))
            throw new TextChannelException("Forbidden", "Acting on administration is not permitted.");
    }

    public async Task RequireAssignmentAsync(Guid actorId, Guid userId, Guid roleId,
        CancellationToken ct = default)
    {
        await RequireHumanTargetAsync(userId, ct);
        // Assignment callers hold their mutation transaction; share these facts only within this operation.
        var access = await _authorization.GetEffectiveBatchAsync([actorId, userId], [], ct);
        var actorIsCreator = actorId == access.CreatorId;
        var actorPermissions = access.GetServerPermissions(actorId);
        if (!actorIsCreator && !actorPermissions.HasFlag(ChannelPermission.ManageRoles))
            throw new TextChannelException("Forbidden", "The requested server operation is not permitted.");
        var permissions = await database.Roles.AsNoTracking().Where(x => x.Id == roleId)
            .Select(x => x.PermissionMask).SingleOrDefaultAsync(ct);
        if (!AdministrationPolicy.CanManagePrivilegedRole(actorIsCreator, permissions, permissions))
            throw new TextChannelException("Forbidden", "Only the creator may assign or remove this role.");
        if (actorIsCreator) return;
        if (!AdministrationPolicy.CanAct(actorIsCreator, actorPermissions, userId == access.CreatorId,
                access.GetServerPermissions(userId), actorId == userId, false))
            throw new TextChannelException("Forbidden", "This member is protected from this action.");
        if (!AdministrationPolicy.CanGrantAdministration(actorIsCreator, actorPermissions, permissions))
            throw new TextChannelException("Forbidden", "Acting on administration is not permitted.");
    }
}
