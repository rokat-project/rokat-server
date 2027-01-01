using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Persists partial profile metadata and avatar changes with activity and retention decisions.</summary>
public sealed class SqliteProfileStore(
    RokatDbContext database,
    AvatarFileStorage files,
    TimeProvider? timeProvider = null,
    ProfileActivityRegistry? activity = null,
    IFileUploadAdmission? uploadAdmission = null) : IProfileStore
{
    private readonly RokatDbContext _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly AvatarFileStorage _files = files ?? throw new ArgumentNullException(nameof(files));
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ProfileActivityRegistry _activity = activity ?? new ProfileActivityRegistry(timeProvider);

    public async Task<ProfileRecord> ReadAsync(SessionPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        await RequireUserAsync(principal, cancellationToken);
        return await ReadRecordAsync(principal.UserId, cancellationToken);
    }

    public async Task<ProfileRecord> UpdateAsync(SessionPrincipal principal, ProfileUpdateData update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var edit = PrepareUpdate(update);
        await RequireUserAsync(principal, cancellationToken);
        if ((update.AvatarData is not null || update.BannerData is not null) && uploadAdmission is not null)
            await uploadAdmission.RequireNewUploadAsync(cancellationToken);
        StoredAvatar? staged = null;
        StoredAvatar? stagedBanner = null;
        if (update.AvatarData is not null)
            staged = await _files.WriteAsync(update.AvatarData, update.AvatarContentType!, cancellationToken);
        try
        {
            if (update.BannerData is not null)
                stagedBanner =
                    await _files.WriteBannerAsync(update.BannerData, update.BannerContentType!, cancellationToken);
            return await CommitUpdateWithRetryAsync(principal, edit, update.ExpectedProfileVersion,
                HasDecorationIntent(update), staged, stagedBanner, cancellationToken);
        }
        catch
        {
            if (staged is not null)
                await DeleteStagedIfUnpublishedAsync(principal.UserId, staged.Key, cancellationToken);
            if (stagedBanner is not null)
                await DeleteStagedIfUnpublishedAsync(principal.UserId, stagedBanner.Key, cancellationToken);
            throw;
        }
    }

    public async Task<AvatarContent> ReadAvatarAsync(SessionPrincipal principal, Guid userId, long version,
        CancellationToken cancellationToken = default)
    {
        await RequireUserAsync(principal, cancellationToken);
        if (version < 1) throw Missing();
        var user = await _database.Users.AsNoTracking().SingleOrDefaultAsync(
                       x => x.Id == userId && x.AvatarVersion == version && x.AvatarStorageKey != null,
                       cancellationToken) ??
                   throw Missing();
        if (user.AvatarStorageKey is not { } key) throw Missing();
        var bytes = await _files.ReadAsync(key, cancellationToken) ?? throw Missing();
        return new AvatarContent(bytes, user.AvatarContentType ?? "image/png");
    }

    public async Task<AvatarContent> ReadBannerAsync(SessionPrincipal principal, Guid userId, long version,
        CancellationToken cancellationToken = default)
    {
        await RequireUserAsync(principal, cancellationToken);
        if (version < 1) throw Missing();
        var user = await _database.Users.AsNoTracking().SingleOrDefaultAsync(
                       x => x.Id == userId && x.BannerVersion == version && x.BannerStorageKey != null,
                       cancellationToken) ??
                   throw Missing();
        var bytes = await _files.ReadAsync(user.BannerStorageKey!, cancellationToken) ?? throw Missing();
        return new AvatarContent(bytes, user.BannerContentType ?? "image/png");
    }

    public async Task<int> PurgeInactiveAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        if (settings.AvatarRetentionDays == 0) return 0;

        var cutoff = RetentionCutoff(_clock.GetUtcNow(), settings.AvatarRetentionDays);
        var candidates = await _database.Users.TagWith("AvatarRetentionCandidates")
            .Where(user => user.BotInstallationId == null && EF.Property<int>(user, "HasDecoration") == 1 &&
                           user.LastSeenAt < cutoff)
            .OrderBy(user => user.LastSeenAt).ThenBy(user => user.Id)
            .Select(user => new { user.Id, user.ProfileVersion }).Take(128).ToArrayAsync(cancellationToken);
        var count = 0;
        foreach (var candidate in candidates)
        {
            await using var tx =
                await _database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            // Clear tracked observations and recheck inside the write transaction so a returning member wins.
            foreach (var entry in _database.ChangeTracker.Entries<User>().ToArray()) entry.State = EntityState.Detached;
            var current = await _database.Users.SingleOrDefaultAsync(x => x.Id == candidate.Id, cancellationToken);
            var fresh = await _database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
            var freshCutoff = RetentionCutoff(_clock.GetUtcNow(), fresh.AvatarRetentionDays);
            if (current is { IsBot: false } && fresh.AvatarRetentionDays != 0 &&
                current.ProfileVersion == candidate.ProfileVersion &&
                current.LastSeenAt < freshCutoff)
            {
                var avatar = current.AvatarStorageKey;
                var banner = current.BannerStorageKey;
                var expiredVersion = current.ProfileVersion;
                current.ClearDecoration();
                var expiration = await _database.ProfileDecorationExpirations
                    .SingleOrDefaultAsync(x => x.UserId == current.Id, cancellationToken);
                if (expiration is null)
                    _database.ProfileDecorationExpirations.Add(new ProfileDecorationExpiration
                    { UserId = current.Id, ProfileVersion = expiredVersion });
                else
                    expiration.ProfileVersion = expiredVersion;
                await _database.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                if (avatar is not null) _files.DeleteAfterCommit(avatar);
                if (banner is not null) _files.DeleteAfterCommit(banner);
                count++;
            }
            else
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
        }

        return count;
    }

    /// <summary>Checks only old file candidates against indexed media keys, keeping each database batch bounded.</summary>
    public async Task PurgeOrphanFilesAsync(CancellationToken cancellationToken = default)
    {
        var serviceDays = await _database.ServerSettings.AsNoTracking().Where(x => x.Id == 1)
            .Select(x => (int?)x.ServiceRetentionDays).SingleOrDefaultAsync(cancellationToken) ?? 1;
        var cutoff = Domain.Operations.DataRetentionPolicy.Cutoff(_clock.GetUtcNow(), serviceDays);
        _files.CleanupTemporaryFiles(cutoff);
        var batch = new List<string>(128);
        foreach (var key in _files.EnumerateCleanupCandidates(cutoff, cancellationToken))
        {
            batch.Add(key);
            if (batch.Count < 128) continue;
            await CleanupBatchAsync(batch, cancellationToken);
            batch.Clear();
        }

        if (batch.Count > 0) await CleanupBatchAsync(batch, cancellationToken);
    }

    private async Task CleanupBatchAsync(List<string> keys, CancellationToken cancellationToken)
    {
        var referenced = await _database.Users.AsNoTracking()
            .Where(user => user.AvatarStorageKey != null && keys.Contains(user.AvatarStorageKey))
            .Select(user => user.AvatarStorageKey!)
            .Union(_database.Users.AsNoTracking()
                .Where(user => user.BannerStorageKey != null && keys.Contains(user.BannerStorageKey))
                .Select(user => user.BannerStorageKey!))
            .ToArrayAsync(cancellationToken);
        var retained = referenced.ToHashSet(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!retained.Contains(key)) _files.Delete(key);
        }
    }

    private static ProfileEdit PrepareUpdate(ProfileUpdateData update)
    {
        if (update is
            {
                DisplayName: null, AvatarData: null, RemoveAvatar: false, BannerData: null, RemoveBanner: false,
                AboutMe: null, CustomStatus: null, AccentColor: null, Links: null, AvatarCrop: null, BannerCrop: null
            })
            throw new ArgumentException("At least one profile field must be provided.", nameof(update));
        if (update.DisplayName is not null &&
            (string.IsNullOrWhiteSpace(update.DisplayName) || update.DisplayName.Trim().Length > 128))
            throw new ArgumentException("The display name is invalid.", nameof(update));
        if (update.AvatarData is not null &&
            (string.IsNullOrWhiteSpace(update.AvatarContentType) || update.AvatarData.Length == 0))
            throw new ArgumentException("The avatar content is invalid.", nameof(update));
        if (update.AvatarData is not null && update.RemoveAvatar)
            throw new ArgumentException("Avatar upload and removal cannot be requested together.", nameof(update));
        if (update.BannerData is not null && (string.IsNullOrWhiteSpace(update.BannerContentType) ||
                                              update.BannerData.Length == 0 || update.RemoveBanner))
            throw new ArgumentException("The banner content or removal flag is invalid.", nameof(update));
        var edit = new ProfileEdit(update.DisplayName, update.RemoveAvatar, null, update.RemoveBanner, null,
            update.AboutMe, update.CustomStatus, update.AccentColor,
            update.Links is null ? null : JsonSerializer.Serialize(update.Links),
            update.AvatarCrop is null ? null : JsonSerializer.Serialize(update.AvatarCrop),
            update.BannerCrop is null ? null : JsonSerializer.Serialize(update.BannerCrop));
        ProfileDecoration.Validate(edit.AboutMe, edit.CustomStatus, edit.AccentColor, edit.LinksJson,
            edit.AvatarCropJson, edit.BannerCropJson);
        return edit;
    }

    private static bool HasDecorationIntent(ProfileUpdateData update) =>
        update.AvatarData is not null || update.RemoveAvatar || update.BannerData is not null || update.RemoveBanner ||
        update.AboutMe is not null || update.CustomStatus is not null || update.AccentColor is not null ||
        update.Links is not null || update.AvatarCrop is not null || update.BannerCrop is not null;

    private async Task<ProfileRecord> CommitUpdateWithRetryAsync(SessionPrincipal principal, ProfileEdit edit,
        long? expectedProfileVersion,
        bool hasDecorationIntent,
        StoredAvatar? staged, StoredAvatar? stagedBanner, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
            try
            {
                return await CommitUpdateAsync(principal, edit, expectedProfileVersion, hasDecorationIntent,
                    staged, stagedBanner, ct);
            }
            catch (Exception exception) when (attempt < 3 && IsTransientWriteFailure(exception))
            {
                foreach (var entry in _database.ChangeTracker.Entries().Where(entry =>
                                 entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                             .ToArray()) entry.State = EntityState.Detached;
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), ct);
            }
    }

    private static bool IsTransientWriteFailure(Exception exception)
    {
        return exception is DbUpdateConcurrencyException ||
               DatabaseFailure.IsWriteConflict(exception);
    }

    private async Task<ProfileRecord> CommitUpdateAsync(SessionPrincipal principal, ProfileEdit edit,
        long? expectedProfileVersion, bool hasDecorationIntent,
        StoredAvatar? staged, StoredAvatar? stagedBanner, CancellationToken ct)
    {
        await using var tx = await _database.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var user = await LockUserAsync(principal, ct);
        if (expectedProfileVersion is { } expected && user.ProfileVersion != expected)
            throw new ProfileException("The profile changed since the Network copy was read.", "ProfileVersionConflict");
        var old = user.AvatarStorageKey;
        var oldBanner = user.BannerStorageKey;
        var oldProfileVersion = user.ProfileVersion;
        user.EditProfile(edit with
        {
            Avatar = staged is null ? null : new ProfileImageReplacement(staged.Key, staged.ContentType, staged.Size),
            Banner = stagedBanner is null
                ? null
                : new ProfileImageReplacement(stagedBanner.Key, stagedBanner.ContentType, stagedBanner.Size)
        });
        var expiration = await _database.ProfileDecorationExpirations
            .SingleOrDefaultAsync(x => x.UserId == user.Id, ct);
        if (expiration is not null && hasDecorationIntent && user.ProfileVersion != oldProfileVersion)
        {
            _database.ProfileDecorationExpirations.Remove(expiration);
            expiration = null;
        }
        await new SqliteSecurityStore(_database).RecordProfileActivityAsync(user, _clock.GetUtcNow(), ct);
        await _database.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (old is not null && (edit.RemoveAvatar || staged is not null) &&
            !string.Equals(old, staged?.Key, StringComparison.Ordinal))
            _files.DeleteAfterCommit(old);
        if (oldBanner is not null && (edit.RemoveBanner || stagedBanner is not null) &&
            !string.Equals(oldBanner, stagedBanner?.Key, StringComparison.Ordinal))
            _files.DeleteAfterCommit(oldBanner);
        return Record(user, expiration?.ProfileVersion);
    }

    private async Task DeleteStagedIfUnpublishedAsync(Guid userId, string stagedKey, CancellationToken ct)
    {
        try
        {
            var published = await _database.Users.AsNoTracking()
                .AnyAsync(
                    user => user.Id == userId &&
                            (user.AvatarStorageKey == stagedKey || user.BannerStorageKey == stagedKey), ct);
            if (!published) _files.Delete(stagedKey);
        }
        catch (Exception exception)
        {
            // An unknown database outcome must retain the staged file for the orphan grace cleanup.
            System.Diagnostics.Trace.TraceWarning(
                "Unable to verify staged avatar publication; deferred cleanup will retry. Error type: {0}",
                exception.GetType().Name);
        }
    }

    private async Task<User> LockUserAsync(SessionPrincipal p, CancellationToken ct)
    {
        // Authentication may already track this session from before image processing or another request step.
        // Re-read durable admission inside the write transaction instead of reusing that identity-map snapshot.
        await LockUserReadAsync(p, ct);
        var locked = await _database.Users.Where(x => x.Id == p.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvatarVersion, x => x.AvatarVersion), ct);
        if (locked == 0) throw new SessionExpiredException();
        foreach (var entry in _database.ChangeTracker.Entries<User>().ToArray()) entry.State = EntityState.Detached;
        return await _database.Users.SingleAsync(x => x.Id == p.UserId, ct);
    }

    private async Task RequireUserAsync(SessionPrincipal p, CancellationToken ct)
    {
        _ = await LockUserReadAsync(p, ct);
    }

    private async Task<AuthSession> LockUserReadAsync(SessionPrincipal p, CancellationToken ct)
    {
        var current = await (from authSession in _database.AuthSessions.AsNoTracking()
                             where authSession.Id == p.SessionId && authSession.UserId == p.UserId
                             from settings in _database.ServerSettings.AsNoTracking()
                             select new { Session = authSession, settings.PasswordVersion }).SingleOrDefaultAsync(ct);
        var session = current?.Session;
        if (session is null || session.RevokedAt.HasValue) throw new SessionRevokedException();
        if (!session.IsUsable(_clock.GetUtcNow()) || session.PasswordVersion != p.PasswordVersion ||
            session.PasswordVersion != current!.PasswordVersion) throw new SessionExpiredException();
        return session;
    }

    private async Task<ProfileRecord> ReadRecordAsync(Guid id, CancellationToken ct)
    {
        var entry = await _database.Users.AsNoTracking().Where(x => x.Id == id)
            .Select(user => new
            {
                User = user,
                ExpiredVersion = _database.ProfileDecorationExpirations.Where(e => e.UserId == user.Id)
                    .Select(e => (long?)e.ProfileVersion).FirstOrDefault()
            }).SingleAsync(ct);
        return Record(entry.User, entry.ExpiredVersion);
    }

    private ProfileRecord Record(User u, long? decorationExpiredVersion)
    {
        var now = _clock.GetUtcNow();
        var presence = _activity.Resolve(u.Id, u.PresencePreference, u.LastSeenAt, now, true);
        return new ProfileRecord(u.Id, u.DisplayName, u.AvatarVersion, u.AvatarStorageKey is not null,
            presence is PresenceStatus.Online or PresenceStatus.Away or PresenceStatus.DoNotDisturb,
            u.BannerVersion, u.BannerStorageKey is not null, u.AboutMe, u.CustomStatus, u.AccentColor,
            JsonSerializer.Deserialize<ProfileLinkDto[]>(u.LinksJson) ?? [], DeserializeCrop(u.AvatarCropJson),
            DeserializeCrop(u.BannerCropJson), u.JoinedAt, u.LastVisibleSeenAt, u.ProfileVersion, presence,
            (PresenceStatus)(int)u.PresencePreference, u.IsBot, decorationExpiredVersion);
    }

    private static ProfileCropDto? DeserializeCrop(string? value)
    {
        return value is null ? null : JsonSerializer.Deserialize<ProfileCropDto>(value);
    }

    private static ProfileException Missing()
    {
        return new ProfileException("Avatar was not found.", "AvatarNotFound");
    }

    private static DateTimeOffset RetentionCutoff(DateTimeOffset now, int days)
    {
        if (days <= 0) return DateTimeOffset.MaxValue;
        try
        {
            return now.Subtract(TimeSpan.FromDays(days));
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}
