using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Implements provider-neutral security persistence and transaction boundaries with EF Core.</summary>
public sealed class SqliteSecurityStore(RokatDbContext database) : ISecurityStore
{
    private static readonly TimeSpan UserActivityPersistenceInterval = TimeSpan.FromSeconds(30);

    public Task<User?> FindUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return FindCurrentAsync(database.Users.Local.FirstOrDefault(x => x.Id == userId),
            () => database.Users.SingleOrDefaultAsync(x => x.Id == userId, cancellationToken), cancellationToken);
    }

    public async Task AddUserAsync(User user, CancellationToken cancellationToken = default)
    {
        await database.Users.AddAsync(user, cancellationToken);
    }

    public async Task RecordProfileActivityAsync(User user, DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        if ((user.LastSeenAt ?? user.JoinedAt) is { } previous && observedAt - previous >= TimeSpan.FromDays(1))
            await new Network.NetworkStore(database)
                .ExpireUserBeforeActivityAsync(user.Id, previous, observedAt, cancellationToken);
        user.RecordActivity(observedAt);
    }

    public async Task RecordUserActivityHeartbeatAsync(Guid userId, DateTimeOffset observedAt,
        DateTimeOffset? knownLastSeenAt,
        CancellationToken cancellationToken = default)
    {
        var utc = observedAt.ToUniversalTime();
        var persistenceCutoff = utc - UserActivityPersistenceInterval;
        if (knownLastSeenAt is { } known && known > persistenceCutoff) return;
        var added = database.ChangeTracker.Entries<User>()
            .FirstOrDefault(entry => entry.State == EntityState.Added && entry.Entity.Id == userId);
        if (added is not null)
        {
            added.Entity.RecordActivity(utc);
            return;
        }
        var ownsTransaction = database.Database.CurrentTransaction is null;
        using var writeLease = ownsTransaction ? await SqliteWriteGate.EnterAsync(database, cancellationToken) : null;
        await using var transaction = ownsTransaction
            ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken)
            : null;
        await SessionMutationAccess.LockUsersAsync(database, [userId], cancellationToken);
        var current = await database.Users.AsNoTracking().Where(user => user.Id == userId)
            .Select(user => new { user.LastSeenAt, user.JoinedAt }).SingleOrDefaultAsync(cancellationToken);
        if (current is null) { if (transaction is not null) await transaction.RollbackAsync(cancellationToken); return; }
        var lastActivity = current.LastSeenAt ?? current.JoinedAt ?? utc;
        var expired = utc - lastActivity >= TimeSpan.FromDays(1) && await new Network.NetworkStore(database)
            .ExpireUserBeforeActivityAsync(userId, lastActivity, utc, cancellationToken);
        // Keep the comparison and assignment atomic so a delayed request cannot replace a newer heartbeat.
        var changed = await database.Users.Where(user => user.Id == userId)
            .Where(user => user.LastSeenAt == null || user.LastSeenAt <= persistenceCutoff)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.LastSeenAt, utc)
                .SetProperty(user => user.LastVisibleSeenAt, user =>
                    user.PresencePreference == PresencePreference.Invisible ? user.LastVisibleSeenAt : utc), cancellationToken);
        if (changed != 0)
        {
            if (expired) await database.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            database.NotifyProfileActivityChanged(userId);
        }
        else if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
    }

    public async Task<ProfileCredential?> LockProfileCredentialAsync(string selector,
        CancellationToken cancellationToken = default)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Profile admission requires a write transaction.");
        var credential = await database.ProfileCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Selector == selector, cancellationToken);
        if (credential is null) return null;
        await SessionMutationAccess.LockUsersAsync(database, [credential.UserId], cancellationToken);
        // Retirement may have erased this credential while admission waited for the profile lock.
        return await database.ProfileCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Selector == selector, cancellationToken);
    }

    public async Task AddProfileCredentialAsync(ProfileCredential credential,
        CancellationToken cancellationToken = default)
    {
        await database.ProfileCredentials.AddAsync(credential, cancellationToken);
    }

    private Task<AuthSession?> FindAuthSessionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return FindCurrentAsync(database.AuthSessions.Local.FirstOrDefault(x => x.Id == id),
            () => database.AuthSessions.SingleOrDefaultAsync(x => x.Id == id, cancellationToken), cancellationToken);
    }

    public async Task<AuthSession?> LockAuthSessionAsync(Guid userId, Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await SessionMutationAccess.LockAsync(database, userId, sessionId, cancellationToken);
        var session = await FindAuthSessionAsync(sessionId, cancellationToken);
        return session?.UserId == userId ? session : null;
    }

    public async Task<AuthSession?>
        FindAuthSessionByAccessSelectorAsync(string selector, CancellationToken cancellationToken = default)
    {
        var session = await FindCurrentAsync(
            database.AuthSessions.Local.FirstOrDefault(x => x.AccessTokenSelector == selector),
            () => database.AuthSessions.SingleOrDefaultAsync(x => x.AccessTokenSelector == selector, cancellationToken),
            cancellationToken);
        return session?.AccessTokenSelector == selector ? session : null;
    }

    public async Task AddAuthSessionAsync(AuthSession session, CancellationToken cancellationToken = default)
    {
        await database.AuthSessions.AddAsync(session, cancellationToken);
    }

    public Task<UserDevice?> FindUserDeviceAsync(Guid userId, Guid deviceId,
        CancellationToken cancellationToken = default) => database.UserDevices
        .SingleOrDefaultAsync(device => device.UserId == userId && device.Id == deviceId, cancellationToken);

    public async Task AddUserDeviceAsync(UserDevice device, CancellationToken cancellationToken = default) =>
        await database.UserDevices.AddAsync(device, cancellationToken);

    public async Task<IReadOnlyList<UserDevice>> FindUserDevicesAsync(Guid userId,
        CancellationToken cancellationToken = default) => await database.UserDevices
        .Where(device => device.UserId == userId).OrderBy(device => device.CreatedAt).ToArrayAsync(cancellationToken);

    public Task<bool> IsCreatorAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().AnyAsync(x => x.CreatorUserId == userId && userId != Guid.Empty,
            cancellationToken);
    }

    public async Task ClaimCreatorAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || (database.Users.Local.All(x => !(x.Id == userId)) &&
                                     !await database.Users.AnyAsync(x => x.Id == userId, cancellationToken)))
            throw new ConnectionSecurityException("An authenticated profile is required.", "Forbidden");
        var settings = await GetConnectionSettingsAsync(cancellationToken)
                       ?? throw new ConnectionSecurityException("Server is not initialized.", "ServerNotInitialized");
        if (!settings.ClaimCreator(userId)) return;
        database.Roles.Add(new Role(ChannelDefaults.CreatorRoleId, ChannelDefaults.CreatorRoleName,
            ChannelDefaults.CreatorPermissions));
        database.UserRoles.Add(new UserRole(userId, ChannelDefaults.CreatorRoleId));
        SqliteAuditWriter.Append(database, userId, "CreatorAssigned", userId);
        await database.SaveChannelChangesAsync(cancellationToken);
        await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, cancellationToken);
    }

    public async Task<IReadOnlyList<AuthSession>> FindActiveAuthSessionsAsync(DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var rows = await database.AuthSessions.AsNoTracking()
            .Where(x => x.RevokedAt == null && x.AccessExpiresAt > now)
            .Select(session => new { session.UserId, session.Id }).ToArrayAsync(cancellationToken);
        await SessionMutationAccess.LockSessionsAsync(database, rows.Select(row => (row.UserId, row.Id)),
            cancellationToken);
        return await database.AuthSessions.Where(x => x.RevokedAt == null && x.AccessExpiresAt > now)
            .OrderBy(x => x.UserId).ThenBy(x => x.Id).ToListAsync(cancellationToken);
    }

    public Task<ServerSettings?> GetServerSettingsAsync(CancellationToken cancellationToken = default)
    {
        return FindCurrentAsync(database.ServerSettings.Local.SingleOrDefault(),
            () => database.ServerSettings.SingleOrDefaultAsync(cancellationToken), cancellationToken);
    }

    public async Task<Domain.Network.NetworkSettings> GetNetworkSettingsAsync(CancellationToken cancellationToken = default)
    {
        await Network.NetworkStore.LockSettingsAsync(database, cancellationToken);
        return await FindCurrentAsync(database.NetworkSettings.Local.SingleOrDefault(),
            () => database.NetworkSettings.SingleOrDefaultAsync(cancellationToken), cancellationToken)
            ?? throw new InvalidOperationException("Network settings are not initialized.");
    }

    public Task<ServerSetupAccess?> GetServerSetupAccessAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking()
            .Select(settings => new ServerSetupAccess(settings.SetupCompleted, settings.CreatorUserId))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<ServerSettings?> GetConnectionSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Connection admission requires a transaction.");
        // SQLite mutations own the writer lock; InnoDB retains this singleton row lock until commit.
        await database.ServerSettings.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, x => x.Name), cancellationToken);
        return await GetServerSettingsAsync(cancellationToken);
    }

    public async Task RunInTransactionAsync(Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        await RunInTransactionAsync<object?>(async ct =>
        {
            await operation(ct);
            return null;
        }, cancellationToken);
    }

    public async Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await operation(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await database.SaveChangesAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Once commit begins, return its result even if the request is cancelled meanwhile.
            // The endpoint can then revoke the known session instead of losing an ambiguous commit acknowledgement.
            await transaction.CommitAsync(CancellationToken.None);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();

            throw;
        }
    }

    private async Task<TEntity?> FindCurrentAsync<TEntity>(TEntity? tracked, Func<Task<TEntity?>> query,
        CancellationToken ct)
        where TEntity : class
    {
        if (tracked is null) return await query();
        // Refresh previously loaded admission facts, retaining pending mutations in this transaction.
        var entry = database.Entry(tracked);
        if (entry.State != EntityState.Unchanged) return tracked;

        await entry.ReloadAsync(ct);
        return entry.State == EntityState.Detached ? null : tracked;
    }

    public async Task RenameServerAsync(string name, CancellationToken cancellationToken = default)
    {
        var settings = await database.ServerSettings.SingleOrDefaultAsync(cancellationToken)
                       ?? throw new ConnectionSecurityException("Server is not initialized.", "ServerNotInitialized");
        settings.Rename(name);
        await database.SaveChangesAsync(cancellationToken);
    }
}
