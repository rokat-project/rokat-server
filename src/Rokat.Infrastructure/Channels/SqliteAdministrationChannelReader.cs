using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Builds the administrator snapshot from public channel/profile fields and a bounded audit history.</summary>
public sealed class SqliteAdministrationChannelReader(RokatDbContext database) : IAdministrationChannelReader
{
    public Task<Guid?> ReadStartTextChannelIdAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().Select(x => x.StartTextChannelId).SingleAsync(cancellationToken);
    }

    public async Task<AdministrationUserRecord?> ReadRoleAssignmentTargetAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        return (await ReadProfilesAsync(userId, cancellationToken)).SingleOrDefault();
    }

    public async Task<AdministrationChannelSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var channelRows = await database.Channels.AsNoTracking().Where(x => !x.IsAfk && x.Type != ChannelType.ForumPost)
            .OrderBy(x => x.Position).ThenBy(x => x.Name).ToListAsync(cancellationToken);
        var announcementChannelId = await database.NewsChannelSettings.AsNoTracking()
            .Where(item => item.Id == 1).Select(item => item.ChannelId).SingleOrDefaultAsync(cancellationToken);
        var channels = channelRows.Select(TextChannelProjection.ForManagement)
            .Select(channel => channel with { IsAnnouncement = channel.Id == announcementChannelId }).ToArray();
        var profiles = await ReadProfilesAsync(null, cancellationToken);
        var overwrites = await database.ChannelRoleOverwrites.AsNoTracking().Select(x =>
                new ChannelOverwriteRecord(x.ChannelId, x.RoleId, x.AllowMask, x.DenyMask, x.Version))
            .ToListAsync(cancellationToken);
        var entries = await database.AuditEntries.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(100)
            .ToListAsync(cancellationToken);
        var names = profiles.ToDictionary(user => user.Id, user => user.DisplayName);
        var roleNames = await database.Roles.AsNoTracking()
            .ToDictionaryAsync(role => role.Id, role => role.Name, cancellationToken);
        var banIds = entries.Where(entry => entry.TargetName is null && entry.TargetId.HasValue &&
                                            entry.Action.Contains("Ban", StringComparison.Ordinal))
            .Select(entry => entry.TargetId!.Value).Distinct().ToArray();
        var banOwners = await ReadBanOwnersAsync(banIds, cancellationToken);
        var audit = entries.Select(entry => new AdministrationAuditRecord(entry.Id, entry.ActorId, entry.Action,
            entry.TargetId, entry.CreatedAt, names.GetValueOrDefault(entry.ActorId), TargetName(entry),
            entry.Action == ChannelAuditChanges.Action ? null : entry.RelatedName,
            ChannelAuditChanges.Read(entry))).ToArray();
        var startTextChannelId = await ReadStartTextChannelIdAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new AdministrationChannelSnapshot(channels, profiles, overwrites, audit, startTextChannelId);

        string? TargetName(Domain.Channels.AuditEntry entry)
        {
            if (entry.TargetName is not null || entry.TargetId is not { } targetId) return entry.TargetName;
            var userId = entry.Action.Contains("Ban", StringComparison.Ordinal)
                ? banOwners.GetValueOrDefault(targetId)
                : targetId;
            return (userId is { } id ? names.GetValueOrDefault(id) : null) ??
                   channelRows.FirstOrDefault(channel => channel.Id == targetId)?.Name ??
                   roleNames.GetValueOrDefault(targetId);
        }
    }

    private async Task<Dictionary<Guid, Guid?>> ReadBanOwnersAsync(Guid[] banIds, CancellationToken cancellationToken)
    {
        if (banIds.Length == 0) return [];
        var fingerprints = database.BanFingerprints.AsNoTracking().Where(x => banIds.Contains(x.BanRuleId));
        var profiles = await fingerprints.Where(x => x.UserId != null)
            .Select(x => new { x.BanRuleId, x.UserId }).ToListAsync(cancellationToken);
        var deviceOwners = await (from fingerprint in fingerprints
                                  join device in database.ProfileDevices.AsNoTracking() on fingerprint.ProfileDeviceId equals device.Id
                                  select new { fingerprint.BanRuleId, UserId = (Guid?)device.UserId }).ToListAsync(cancellationToken);
        return profiles.Concat(deviceOwners).GroupBy(item => item.BanRuleId)
            .ToDictionary(group => group.Key, group => group.First().UserId);
    }

    private async Task<IReadOnlyList<AdministrationUserRecord>> ReadProfilesAsync(Guid? userId,
        CancellationToken cancellationToken)
    {
        var eligible = database.Users.AsNoTracking()
            .Where(user => user.BotInstallationId == null && user.IncomingWebhookId == null &&
                           database.ProfileCredentials.Any(credential => credential.UserId == user.Id));
        var roleAssignments = database.UserRoles.AsNoTracking();
        if (userId is { } id)
        {
            eligible = eligible.Where(user => user.Id == id);
            roleAssignments = roleAssignments.Where(assignment => assignment.UserId == id);
        }

        var users = await eligible.OrderBy(user => user.DisplayName)
            .Select(user => new { user.Id, user.DisplayName }).ToListAsync(cancellationToken);
        if (users.Count == 0) return [];
        var assignments = (await roleAssignments.ToListAsync(cancellationToken)).ToLookup(row => row.UserId);
        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetEffectiveBatchAsync((Guid[])[.. users.Select(user => user.Id)], [], cancellationToken);
        return (AdministrationUserRecord[])[.. users.Select(user => new AdministrationUserRecord(user.Id, user.DisplayName,
            (Guid[])[.. assignments[user.Id].Select(row => row.RoleId)],
            permissions.GetServerPermissions(user.Id), user.Id == permissions.CreatorId))];
    }
}
