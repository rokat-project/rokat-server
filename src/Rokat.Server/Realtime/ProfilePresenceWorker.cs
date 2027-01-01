using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Realtime;

/// <summary>Publishes committed profile changes and cached directory transitions with bounded refreshes and delivery retry.</summary>
public sealed class ProfilePresenceWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ProfilePresenceWorker> logger,
    TimeProvider? timeProvider = null,
    PresenceChangeJournal? changes = null,
    ProfileActivityRegistry? activity = null) : BackgroundService
{
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);
    private const int QueryBatchSize = 128;
    private readonly Dictionary<Guid, long> _profileVersions = [];
    private readonly Dictionary<Guid, UserObservation> _users = [];
    private readonly Dictionary<Guid, RoleObservation> _roles = [];
    private readonly Dictionary<Guid, Guid[]> _assignments = [];
    private readonly Dictionary<Guid, DirectoryEntry> _directory = [];
    private readonly SortedDictionary<DateTimeOffset, HashSet<Guid>> _deadlines = [];
    private readonly Dictionary<Guid, DateTimeOffset> _userDeadlines = [];
    private readonly SemaphoreSlim _polling = new(1, 1);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ProfileActivityRegistry _activity = activity ?? new ProfileActivityRegistry(timeProvider);
    private bool _profileBaselineEstablished;
    private bool _directoryEstablished;
    private long _observedRevision;
    private long _directoryVersion;
    private DateTimeOffset _nextReconciliation;
    private DateTimeOffset _lastObservation;
    private DateTimeOffset? _nextDeadline;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), _clock);
        do
        {
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "ProfilePresenceInvalidation");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task PollAsync(CancellationToken cancellationToken = default)
    {
        await _polling.WaitAsync(cancellationToken);
        try
        {
            await PollCoreAsync(cancellationToken);
        }
        finally
        {
            _polling.Release();
        }
    }

    private async Task PollCoreAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var revision = changes?.CaptureProfiles(_observedRevision);
        var fullRefresh = !_directoryEstablished || now >= _nextReconciliation || now < _lastObservation ||
                          revision?.FullRefresh == true;
        var dirtyIds = revision?.DirtyIds ?? [];
        if (!fullRefresh && dirtyIds.Count == 0 && (_nextDeadline is null || _nextDeadline > now)) return;
        var dirtyUsers = dirtyIds.ToHashSet();
        var dueIds = _deadlines.TakeWhile(pair => pair.Key <= now).SelectMany(pair => pair.Value).ToHashSet();

        logger.LogTrace("Refreshing changed profile and member presence projections.");
        await using var scope = scopeFactory.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<ProfilePresencePublisher>();
        var observedUsers = new Dictionary<Guid, UserObservation>();
        var observedAssignments = new Dictionary<Guid, Guid[]>();
        Dictionary<Guid, RoleObservation>? observedRoles = null;
        if (fullRefresh || dirtyIds.Count > 0)
        {
            var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
            await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
            if (fullRefresh)
            {
                observedUsers = await ProjectUsers(database).ToDictionaryAsync(user => user.UserId, cancellationToken);
                observedRoles = await database.Roles.AsNoTracking()
                    .Select(role => new RoleObservation(role.Id, role.Name, role.Position))
                    .ToDictionaryAsync(role => role.RoleId, cancellationToken);
                var rows = await database.UserRoles.AsNoTracking().Select(assignment =>
                        new AssignmentObservation(assignment.UserId, assignment.RoleId))
                    .ToArrayAsync(cancellationToken);
                observedAssignments = rows.ToLookup(row => row.UserId, row => row.RoleId)
                    .ToDictionary(group => group.Key, group => group.ToArray());
            }
            else
            {
                foreach (var batch in dirtyIds.Chunk(QueryBatchSize))
                {
                    var batchUsers = await ProjectUsers(database, batch).ToArrayAsync(cancellationToken);
                    foreach (var user in batchUsers) observedUsers[user.UserId] = user;
                    var rows = await database.UserRoles.AsNoTracking()
                        .Where(assignment => Enumerable.Contains(batch, assignment.UserId))
                        .Select(assignment => new AssignmentObservation(assignment.UserId, assignment.RoleId))
                        .ToArrayAsync(cancellationToken);
                    foreach (var group in rows.ToLookup(row => row.UserId, row => row.RoleId))
                        observedAssignments[group.Key] = [.. group];
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (!_profileBaselineEstablished)
        {
            foreach (var user in observedUsers.Values) _profileVersions[user.UserId] = user.ProfileVersion;
            _profileBaselineEstablished = true;
        }
        else
        {
            foreach (var user in observedUsers.Values)
            {
                if (_profileVersions.TryGetValue(user.UserId, out var version) &&
                    version == user.ProfileVersion) continue;
                if (user.ProfileVersion > 0 || _profileVersions.ContainsKey(user.UserId))
                    await publisher.PublishAsync(
                        new ProfileChanged(user.UserId, user.AvatarVersion, user.ProfileVersion, user.BannerVersion),
                        cancellationToken);
                _profileVersions[user.UserId] = user.ProfileVersion;
            }
        }

        var roleMap = observedRoles ?? _roles;
        var updateIds = fullRefresh
            ? observedUsers.Keys.Concat(_users.Keys).ToHashSet()
            : dirtyIds.Concat(dueIds).ToHashSet();
        var entries = new Dictionary<Guid, DirectoryEntry>();
        foreach (var userId in updateIds)
        {
            var user = observedUsers.GetValueOrDefault(userId);
            if (!fullRefresh && !dirtyUsers.Contains(userId)) user = _users.GetValueOrDefault(userId);
            if (user is null) continue;
            var userRoles = fullRefresh || dirtyUsers.Contains(userId)
                ? observedAssignments.GetValueOrDefault(userId) ?? []
                : _assignments.GetValueOrDefault(userId) ?? [];
            var visibleRoles = userRoles.Select(roleMap.GetValueOrDefault).OfType<RoleObservation>()
                .OrderBy(role => role.Position).ThenBy(role => role.RoleId).ToArray();
            entries[userId] = new DirectoryEntry(user.DisplayName,
                _activity.Resolve(userId, user.Preference, user.LastSeenAt, now),
                user.AvatarVersion, user.HasAvatar, visibleRoles, user.ProfileVersion);
        }

        var directoryChanged = !_directoryEstablished || updateIds.Any(userId =>
            !EntriesEqual(_directory.GetValueOrDefault(userId), entries.GetValueOrDefault(userId)));
        if (directoryChanged)
        {
            var versionStamp = Math.Max(_directoryVersion + 1, now.ToUnixTimeMilliseconds());
            await publisher.PublishAsync(new MemberPresenceChanged(versionStamp), cancellationToken);
            _directoryVersion = versionStamp;
        }

        foreach (var userId in updateIds)
        {
            if (entries.TryGetValue(userId, out var entry)) _directory[userId] = entry;
            else _directory.Remove(userId);
            if (fullRefresh || dirtyUsers.Contains(userId))
            {
                if (observedUsers.TryGetValue(userId, out var user))
                {
                    _users[userId] = user;
                }
                else
                {
                    _users.Remove(userId);
                    _profileVersions.Remove(userId);
                }

                if (observedAssignments.TryGetValue(userId, out var userRoles)) _assignments[userId] = userRoles;
                else _assignments.Remove(userId);
            }

            UpdateDeadline(userId, _users.GetValueOrDefault(userId), now);
        }

        _nextDeadline = _deadlines.Count == 0 ? null : _deadlines.First().Key;
        if (observedRoles is not null)
        {
            _roles.Clear();
            foreach (var role in observedRoles) _roles.Add(role.Key, role.Value);
        }

        _directoryEstablished = true;
        _observedRevision = revision?.Revision ?? _observedRevision;
        _lastObservation = now;
        if (fullRefresh) _nextReconciliation = now + ReconciliationInterval;
    }

    private static IQueryable<UserObservation> ProjectUsers(RokatDbContext database, Guid[]? ids = null)
    {
        var query = database.Users.AsNoTracking()
            .Where(user => database.ProfileCredentials.Any(credential => credential.UserId == user.Id));
        if (ids is not null) query = query.Where(user => Enumerable.Contains(ids, user.Id));
        return query.Select(user => new UserObservation(user.Id, user.DisplayName, user.LastSeenAt, user.AvatarVersion,
            user.AvatarStorageKey != null, user.ProfileVersion, user.BannerVersion, user.PresencePreference));
    }

    private static bool IsOnline(UserObservation user, DateTimeOffset now)
    {
        return user.LastSeenAt is { } seen && seen <= now &&
               now - seen < PresenceConstants.OnlineTimeToLive;
    }

    private static bool EntriesEqual(DirectoryEntry? left, DirectoryEntry? right)
    {
        return ReferenceEquals(left, right) ||
               left is not null && right is not null && left.DisplayName == right.DisplayName &&
               left.Presence == right.Presence &&
               left.AvatarVersion == right.AvatarVersion && left.HasAvatar == right.HasAvatar &&
               left.ProfileVersion == right.ProfileVersion && left.Roles.SequenceEqual(right.Roles);
    }

    private void UpdateDeadline(Guid userId, UserObservation? user, DateTimeOffset now)
    {
        if (_userDeadlines.Remove(userId, out var previous) && _deadlines.TryGetValue(previous, out var previousUsers))
        {
            previousUsers.Remove(userId);
            if (previousUsers.Count == 0) _deadlines.Remove(previous);
        }

        if (user is null) return;
        var next = _activity.NextExpiry(userId, now);
        if (user.LastSeenAt is { } seen)
        {
            DateTimeOffset? persistedExpiry = seen > now
                ? seen
                : IsOnline(user, now)
                    ? seen + PresenceConstants.OnlineTimeToLive
                    : null;
            if (persistedExpiry is not null && (next is null || persistedExpiry < next)) next = persistedExpiry;
        }

        if (next is null) return;
        if (!_deadlines.TryGetValue(next.Value, out var nextUsers)) _deadlines.Add(next.Value, nextUsers = []);
        nextUsers.Add(userId);
        _userDeadlines.Add(userId, next.Value);
    }

    private sealed record UserObservation(
        Guid UserId,
        string DisplayName,
        DateTimeOffset? LastSeenAt,
        long AvatarVersion,
        bool HasAvatar,
        long ProfileVersion,
        long BannerVersion,
        Rokat.Domain.Security.PresencePreference Preference);

    private sealed record RoleObservation(Guid RoleId, string Name, int Position);

    private sealed record AssignmentObservation(Guid UserId, Guid RoleId);

    private sealed record DirectoryEntry(
        string DisplayName,
        PresenceStatus Presence,
        long AvatarVersion,
        bool HasAvatar,
        RoleObservation[] Roles,
        long ProfileVersion);
}
