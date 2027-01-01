using System.Security.Cryptography;
using System.Buffers.Binary;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Network;
using Rokat.Application.Security;
using Rokat.Domain.Network;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Network;

/// <summary>Persists Network settings and user-owned encrypted state in atomic database operations.</summary>
public sealed class NetworkStore(RokatDbContext database, INetworkSpaceAdmission? spaceAdmission = null,
    TimeProvider? timeProvider = null) : INetworkStore
{
    private DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();

    public async Task<NetworkSettingsDto> GetOwnerSettingsAsync(CancellationToken cancellationToken = default)
    {
        // Keep the entry count and its byte total in a single database snapshot. Regular capability
        // checks and periodic history sampling only need the inexpensive settings row.
        var usage = await database.NetworkSettings.AsNoTracking().Where(row => row.Id == 1)
            .Select(row => new { Settings = row, Entries = database.Set<NetworkContributionEntryRecord>().LongCount() })
            .SingleOrDefaultAsync(cancellationToken);
        var server = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        return ToDto(usage?.Settings ?? new NetworkSettings(), server) with { RecommendationCount = usage?.Entries ?? 0L };
    }

    public async Task<NetworkSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetNetworkSettingsAsync(cancellationToken, tracked: false);
        var server = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        return ToDto(settings, server);
    }

    internal async Task ApplySetupOptionsAsync(Guid creatorUserId, NetworkOptionsDto options,
        CancellationToken cancellationToken = default)
    {
        var server = await database.ServerSettings.SingleAsync(cancellationToken);
        if (server.CreatorUserId != creatorUserId) throw new NetworkException("Forbidden");
        var settings = await GetNetworkSettingsAsync(cancellationToken);
        if (!NetworkOptionsPolicy.IsValid(options)) throw new NetworkException("NetworkInvalidRequest");
        settings.Apply(options.Enabled, options.Profiles, options.Recommendations, options.Publication,
            options.QuotaBytes, options.Categories, options.Tags, options.Language, options.Description);
    }

    public async Task<NetworkSettingsDto> UpdateSettingsAsync(SessionPrincipal principal,
        UpdateNetworkSettingsRequest request, CancellationToken cancellationToken = default)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var server = await database.ServerSettings.SingleAsync(cancellationToken);
        if (server.CreatorUserId != principal.UserId) throw new NetworkException("Forbidden");
        await VerifySessionAsync(principal, cancellationToken);
        var settings = await GetNetworkSettingsAsync(cancellationToken);
        if (settings.Revision != request.ExpectedRevision || request.InstanceId != server.InstanceId)
            throw new NetworkException("NetworkConflict");
        if (!NetworkOptionsPolicy.IsValid(request.Options)) throw new NetworkException("NetworkInvalidRequest");
        var current = ToOptions(settings);
        var confirm = request.Confirmation;
        var requiresConfirmation = current.Enabled && (!request.Options.Enabled ||
            current.Profiles && !request.Options.Profiles || current.Recommendations && !request.Options.Recommendations ||
            current.Publication && !request.Options.Publication) ||
            request.Options.QuotaBytes < settings.QuotaBytes && request.Options.QuotaBytes < settings.UsedBytes;
        if (requiresConfirmation && (confirm is null || confirm.InstanceId != server.InstanceId ||
            confirm.Revision != settings.Revision || confirm.Options != request.Options ||
            confirm.OverQuota != request.Options.QuotaBytes < settings.UsedBytes))
            throw new NetworkException("NetworkConfirmationRequired");
        settings.Apply(request.Options.Enabled, request.Options.Profiles, request.Options.Recommendations,
            request.Options.Publication, request.Options.QuotaBytes, request.Options.Categories,
            request.Options.Tags, request.Options.Language, request.Options.Description);
        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return ToDto(settings, server);
    }

    public async Task<NetworkProfileDto?> GetProfileAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await EnsureReadableAsync(cancellationToken);
        await ExpireIfInactiveAsync(userId, cancellationToken);
        var profile = await database.Set<NetworkProfileRecord>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == userId && !x.Deleted && x.Payload != null, cancellationToken);
        if (profile?.Payload is null) return null;
        var server = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        return new NetworkProfileDto(server.InstanceId, userId, profile.Revision, profile.Generation,
            profile.UpdatedAt ?? Now, profile.Payload);
    }

    public async Task<NetworkProfileStateDto> GetProfileStateAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        await EnsureReadableAsync(cancellationToken);
        await ExpireIfInactiveAsync(userId, cancellationToken);
        await using var snapshot = await database.BeginReadSnapshotAsync(cancellationToken);
        var metadata = await database.Set<NetworkProfileRecord>().AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => new { x.Revision, x.Generation, x.Deleted, UpdatedAt = x.Payload == null ? null : x.UpdatedAt, x.LastRequestId })
            .SingleOrDefaultAsync(cancellationToken);
        if (metadata is null)
        {
            await snapshot.CommitAsync(cancellationToken);
            return new NetworkProfileStateDto(0, Guid.Empty, false, null, null, [], null);
        }
        var devices = await database.Set<NetworkProfileDeviceRecord>().AsNoTracking().Where(x => x.UserId == userId &&
                database.UserDevices.Any(device => device.UserId == userId && device.Id == x.DeviceId && device.RevokedAt == null))
            .Select(x => new { x.DeviceId, x.PublicKey, x.Envelope }).ToArrayAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        return new NetworkProfileStateDto(metadata.Revision, metadata.Generation, metadata.Deleted, metadata.UpdatedAt,
            metadata.LastRequestId, (NetworkDeviceKeyDto[])[.. devices.Select(x => new NetworkDeviceKeyDto(x.DeviceId, x.PublicKey))],
            devices.SingleOrDefault(x => x.DeviceId == deviceId)?.Envelope is { Length: > 0 } key ? key : null);
    }

    public async Task<NetworkProfileDto> RecoverAsync(NetworkRecoverRequest request, CancellationToken cancellationToken = default)
    {
        if (request is not { Locator.Length: 32 } || request.Proof is not { Length: 32 })
            throw new NetworkException("NetworkNotFound");
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await EnsureReadableAsync(cancellationToken);
        var hash = SHA256.HashData(request.Proof);
        // Prove knowledge of the independent read secret before materializing any large ciphertext.
        var match = await database.Set<NetworkProfileRecord>().AsNoTracking()
            .Where(x => x.Locator == request.Locator && !x.Deleted && x.Payload != null)
            .Select(x => new { x.UserId, x.ProofHash, x.Revision }).SingleOrDefaultAsync(cancellationToken);
        if (match?.ProofHash is null || !CryptographicOperations.FixedTimeEquals(match.ProofHash, hash))
            throw new NetworkException("NetworkNotFound");
        if (await ExpireUnderLockAsync(match.UserId, Now, cancellationToken))
        {
            await database.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            throw new NetworkException("NetworkNotFound");
        }
        await EnsureReadableAsync(cancellationToken);
        var profile = await database.Set<NetworkProfileRecord>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == match.UserId && x.Revision == match.Revision &&
                x.Locator == request.Locator && !x.Deleted, cancellationToken);
        if (profile?.Payload is null || profile.ProofHash is null ||
            !CryptographicOperations.FixedTimeEquals(profile.ProofHash, hash))
            throw new NetworkException("NetworkNotFound");
        var server = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new NetworkProfileDto(server.InstanceId, profile.UserId, profile.Revision, profile.Generation,
            profile.UpdatedAt ?? Now, profile.Payload);
    }

    public async Task<NetworkProfileStateDto> WriteProfileAsync(SessionPrincipal principal, Guid deviceId,
        NetworkWriteProfileRequest request, CancellationToken cancellationToken = default)
    {
        if (!NetworkProfilePolicy.IsValid(request)) throw new NetworkException("NetworkInvalidRequest");
        if (principal.DeviceId != deviceId) throw new NetworkException("Forbidden");
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await VerifySessionAsync(principal, cancellationToken);
        var options = await RequireWritableAsync(false, cancellationToken);
        await RejectExpiredWriteAsync(principal.UserId, options, cancellationToken);
        var profile = await database.Set<NetworkProfileRecord>().Include(x => x.Devices)
            .SingleOrDefaultAsync(x => x.UserId == principal.UserId, cancellationToken);
        if (profile?.LastRequestId == request.RequestId)
        {
            await tx.CommitAsync(cancellationToken);
            return ToState(profile, deviceId);
        }
        var currentRevision = profile?.Revision ?? 0;
        if (request.ExpectedRevision != currentRevision) throw new NetworkException("NetworkConflict");
        if (profile is null && request.ExpectedGeneration != Guid.Empty ||
            profile is not null && request.ExpectedGeneration != profile.Generation)
            throw new NetworkException("NetworkGenerationConflict");
        if (profile?.Deleted == true && request is { Resume: false, Payload: not null })
            throw new NetworkException("NetworkResumeRequired");
        var rotate = profile is not null && request.Generation != profile.Generation;
        if (rotate && NetworkGeneration.Epoch(request.Generation) <= NetworkGeneration.Epoch(profile!.Generation))
            throw new NetworkException("NetworkGenerationConflict");
        var expiredCopy = profile is { Payload: null };
        if (profile is not null && !rotate && !profile.Deleted && !expiredCopy &&
            (profile.Locator is null || profile.ProofHash is null ||
             !CryptographicOperations.FixedTimeEquals(profile.Locator, request.Locator) ||
             !CryptographicOperations.FixedTimeEquals(profile.ProofHash, SHA256.HashData(request.Proof))))
            throw new NetworkException("Forbidden");
        if (rotate && request.Payload is null && !expiredCopy ||
            request.Payload is null && !rotate && profile?.Payload is null)
            throw new NetworkException("NetworkInvalidRequest");

        if (rotate && request.Payload is null)
        {
            profile!.Generation = request.Generation;
            profile.Locator = null; profile.ProofHash = null; profile.Payload = null;
            // No encrypted synchronization key is kept on an empty location.
            foreach (var registration in profile.Devices) registration.Envelope = [];
            profile.LastRequestId = request.RequestId;
            profile.Revision = checked(profile.Revision + 1); profile.UpdatedAt = null;
            await database.SaveChangesAsync(cancellationToken); await tx.CommitAsync(cancellationToken);
            return ToState(profile, deviceId);
        }

        var oldSize = profile is null ? 0 : ProfileSize(profile);
        profile ??= new NetworkProfileRecord { UserId = principal.UserId, Revision = 0, Generation = request.Generation };
        var newRecord = database.Entry(profile).State == EntityState.Detached;
        if (request.DevicePublicKey is { Length: > 0 } key)
        {
            var wrap = request.Envelopes?.SingleOrDefault(x => x.DeviceId == deviceId)?.Envelope ?? [];
            if (wrap.Length == 0) throw new NetworkException("NetworkInvalidRequest");
            var existing = profile.Devices.SingleOrDefault(x => x.DeviceId == deviceId);
            if (existing is null) profile.Devices.Add(new NetworkProfileDeviceRecord { UserId = profile.UserId, DeviceId = deviceId, PublicKey = key, Envelope = wrap });
            else { existing.PublicKey = key; existing.Envelope = wrap; }
        }
        else if (!rotate && profile.Devices.All(x => x.DeviceId != deviceId)) throw new NetworkException("NetworkInvalidRequest");
        if (rotate || expiredCopy)
        {
            var activeDeviceIds = await database.UserDevices.Where(x => x.UserId == principal.UserId && x.RevokedAt == null)
                .Select(x => x.Id).ToHashSetAsync(cancellationToken);
            foreach (var revoked in profile.Devices.Where(device => !activeDeviceIds.Contains(device.DeviceId)).ToArray())
                profile.Devices.Remove(revoked);
            var envelopes = (request.Envelopes ?? []).ToDictionary(item => item.DeviceId);
            foreach (var device in profile.Devices)
            {
                if (!envelopes.TryGetValue(device.DeviceId, out var item))
                    throw new NetworkException("NetworkInvalidRequest");
                device.Envelope = item.Envelope;
            }
            profile.Generation = request.Generation;
        }
        profile.Locator = [.. request.Locator];
        profile.ProofHash = SHA256.HashData(request.Proof);
        if (request.Payload is not null) profile.Payload = [.. request.Payload];
        profile.Deleted = false;
        // Return the same precision that both providers persist. The next state poll must not
        // turn an unchanged timestamp into an edit of the client's encrypted journal.
        profile.UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(Now.ToUnixTimeMilliseconds());
        profile.LastRequestId = request.RequestId;
        profile.Revision = checked(profile.Revision + 1);
        var newSize = ProfileSize(profile);
        var delta = newSize - oldSize;
        if (delta > 0) await RequireGrowthAsync(options, delta, cancellationToken);
        options.AdjustProfileUsage(delta, oldSize == 0 ? 1 : 0);
        if (newRecord) database.Add(profile);
        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return ToState(profile, deviceId);
    }

    public async Task<NetworkProfileStateDto> DeleteProfileAsync(SessionPrincipal principal,
        NetworkDeleteProfileRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || request.RequestId == Guid.Empty) throw new NetworkException("NetworkInvalidRequest");
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await VerifySessionAsync(principal, cancellationToken);
        var settings = await RequireWritableAsync(false, cancellationToken);
        await RejectExpiredWriteAsync(principal.UserId, settings, cancellationToken);
        var profile = await database.Set<NetworkProfileRecord>().Include(x => x.Devices)
            .SingleOrDefaultAsync(x => x.UserId == principal.UserId, cancellationToken) ?? throw new NetworkException("NetworkNotFound");
        if (profile.LastRequestId == request.RequestId) return ToState(profile, principal.DeviceId ?? Guid.Empty);
        if (profile.Revision != request.ExpectedRevision || profile.Generation != request.ExpectedGeneration) throw new NetworkException("NetworkConflict");
        settings.AdjustProfileUsage(-ProfileSize(profile), profile.Payload is null ? 0 : -1);
        profile.Payload = null; profile.Locator = null; profile.ProofHash = null;
        profile.Devices.Clear(); profile.Deleted = true; profile.LastRequestId = request.RequestId;
        profile.Revision = checked(profile.Revision + 1); profile.UpdatedAt = null;
        await database.SaveChangesAsync(cancellationToken); await tx.CommitAsync(cancellationToken);
        return ToState(profile, principal.DeviceId ?? Guid.Empty);
    }
    public async Task<NetworkContributionStateDto> GetContributionStateAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await EnsureReadableAsync(cancellationToken, recommendations: true);
        await ExpireIfInactiveAsync(userId, cancellationToken);
        var state = await database.Set<NetworkContributionRecord>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        return state is null ? new NetworkContributionStateDto(0, true, 0, null, null) :
            new NetworkContributionStateDto(state.Revision, state.Participating, state.DecisionRevision,
                state.LastRequestId, state.Participating ? state.Digest : null);
    }

    public async Task<NetworkContributionStateDto> WriteContributionAsync(SessionPrincipal principal,
        NetworkContributionRequest? request, CancellationToken cancellationToken = default)
    {
        if (request?.Entries is null || request.RequestId == Guid.Empty || request.Entries.Count > 4096 ||
            request.DecisionRevision is < 0 or long.MaxValue || request.ExpectedDecisionRevision < 0 ||
            request.Entries.Any(x => x is not { Length: > 0 and <= 2048 })) throw new NetworkException("NetworkInvalidRequest");
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await VerifySessionAsync(principal, cancellationToken);
        var options = await RequireWritableAsync(true, cancellationToken);
        await RejectExpiredWriteAsync(principal.UserId, options, cancellationToken);
        var existing = await database.Set<NetworkContributionRecord>().Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.UserId == principal.UserId, cancellationToken);
        if (existing?.LastRequestId == request.RequestId) return ToContributionState(existing);
        if ((existing?.Revision ?? 0) != request.ExpectedRevision) throw new NetworkException("NetworkConflict");
        var oldDecision = existing?.DecisionRevision ?? 0;
        if (request.ExpectedDecisionRevision != oldDecision) throw new NetworkException("NetworkConflict");
        var participating = request.Participating ?? existing?.Participating ?? true;
        var decision = request.Participating is null ? oldDecision : request.DecisionRevision;
        if (request.Participating == true && request.DecisionRevision <= oldDecision ||
            request.Participating == false && request.DecisionRevision < oldDecision) throw new NetworkException("NetworkConflict");
        if (!participating && request.Entries.Count != 0) throw new NetworkException("NetworkInvalidRequest");
        var entries = participating ? request.Entries : (byte[][])[];
        var digestInput = new byte[entries.Sum(x => 4 + x.Length)];
        var digestOffset = 0;
        foreach (var entry in entries)
        {
            BinaryPrimitives.WriteInt32LittleEndian(digestInput.AsSpan(digestOffset, 4), entry.Length);
            digestOffset += 4;
            entry.CopyTo(digestInput, digestOffset);
            digestOffset += entry.Length;
        }
        var digest = SHA256.HashData(digestInput);
        var size = entries.Count == 0 ? 0 : entries.Sum(x => (long)x.Length + 16) + digest.Length;
        var oldSize = existing?.SizeBytes ?? 0;
        var delta = size - oldSize;
        if (delta > 0) await RequireGrowthAsync(options, delta, cancellationToken);
        if (existing is null)
        {
            existing = new NetworkContributionRecord { UserId = principal.UserId };
            database.Add(existing);
        }
        // Pages resume after the last ShuffleId they returned. Re-encoding an unchanged record must keep
        // that sorting key, otherwise a replacement by the author moves already delivered records behind
        // the cursor and moves undelivered ones before it, losing recommendations from the current pass.
        var retained = new Dictionary<string, Queue<NetworkContributionEntryRecord>>(StringComparer.Ordinal);
        foreach (var entry in existing.Entries.OrderBy(item => item.Position))
        {
            var key = Convert.ToHexString(entry.Value);
            if (!retained.TryGetValue(key, out var matches)) retained[key] = matches = new Queue<NetworkContributionEntryRecord>();
            matches.Enqueue(entry);
        }
        var replacement = new List<NetworkContributionEntryRecord>(entries.Count);
        var moved = false;
        foreach (var value in entries)
        {
            var previous = retained.TryGetValue(Convert.ToHexString(value), out var matches)
                           && matches.TryDequeue(out var match) ? match : null;
            if (previous is not null)
                moved |= previous.Position != replacement.Count;
            replacement.Add(new NetworkContributionEntryRecord
            {
                UserId = principal.UserId,
                Position = replacement.Count,
                Value = [.. value],
                ShuffleId = previous?.ShuffleId ?? Guid.NewGuid()
            });
        }
        existing.Entries.Clear();
        // Position is part of the primary key. Free the unique shuffle IDs before swapping
        // positions, keeping both writes inside the same transaction and quota lock.
        if (moved) await database.SaveChangesAsync(cancellationToken);
        existing.Entries = replacement;
        options.AdjustRecommendationUsage(delta);
        existing.SizeBytes = size; existing.Digest = digest; existing.Participating = participating;
        existing.DecisionRevision = decision; existing.Revision = checked(existing.Revision + 1);
        existing.LastRequestId = request.RequestId;
        await database.SaveChangesAsync(cancellationToken); await tx.CommitAsync(cancellationToken);
        return ToContributionState(existing);
    }

    public async Task<NetworkPageDto> GetContributionPageAsync(Guid userId, string? cursor,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadableAsync(cancellationToken, recommendations: true);
        Guid? after = null;
        if (cursor is not null)
        {
            try
            {
                var bytes = Convert.FromBase64String(cursor);
                if (bytes.Length != 16) throw new FormatException();
                after = new Guid(bytes);
            }
            catch (FormatException) { throw new NetworkException("NetworkInvalidRequest"); }
        }
        var cutoff = (await GetNetworkSettingsAsync(cancellationToken, tracked: false)).Cutoff(Now);
        var values = await (from entry in database.Set<NetworkContributionEntryRecord>().AsNoTracking()
                            join owner in database.Users.AsNoTracking() on entry.UserId equals owner.Id
                            where entry.UserId != userId && (owner.LastSeenAt ?? owner.JoinedAt) > cutoff &&
                                  (after == null || entry.ShuffleId.CompareTo(after.Value) > 0)
                            orderby entry.ShuffleId
                            select new { entry.ShuffleId, entry.Value })
            .Take(129).ToArrayAsync(cancellationToken);
        var page = values.Take(128).Select(x => x.Value).ToArray();
        var cursorValue = values.Length > 128 ? Convert.ToBase64String(values[127].ShuffleId.ToByteArray()) : null;
        return new NetworkPageDto(page, cursorValue);
    }

    public async Task<int> PurgeExpiredProfilesAsync(DateTimeOffset now, int batchSize,
        CancellationToken cancellationToken = default)
    {
        if (batchSize is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(batchSize));
        var settings = await GetNetworkSettingsAsync(cancellationToken, tracked: false);
        var cutoff = settings.Cutoff(now);
        var users = await database.Users.AsNoTracking().Where(u => (u.LastSeenAt ?? u.JoinedAt) <= cutoff &&
                (database.Set<NetworkProfileRecord>().Any(p => p.UserId == u.Id && p.Payload != null && !p.Deleted) ||
                 database.Set<NetworkContributionRecord>().Any(c => c.UserId == u.Id && c.SizeBytes > 0)))
            .OrderBy(u => u.Id).Select(u => u.Id).Take(batchSize).ToArrayAsync(cancellationToken);
        var removed = 0;
        foreach (var id in users)
        {
            using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
            await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
            // The context is shared across the batch. Never reuse tracked counters or a prior user's policy.
            database.ChangeTracker.Clear();
            if (await ExpireUnderLockAsync(id, now, cancellationToken))
            {
                await database.SaveChangesAsync(cancellationToken);
                removed++;
            }
            await tx.CommitAsync(cancellationToken);
        }
        return removed;
    }

    private async Task VerifySessionAsync(SessionPrincipal principal, CancellationToken cancellationToken)
    {
        await SessionMutationAccess.LockAsync(database, principal.UserId, principal.SessionId, cancellationToken);
        var now = Now;
        var session = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(x =>
            x.UserId == principal.UserId && x.Id == principal.SessionId && x.RevokedAt == null &&
            x.PasswordVersion == principal.PasswordVersion && x.AccessExpiresAt > now, cancellationToken);
        if (session is null || session.DeviceId != principal.DeviceId ||
            session.DeviceId is { } id && !await database.UserDevices.AsNoTracking().AnyAsync(device =>
                device.UserId == principal.UserId && device.Id == id && device.RevokedAt == null, cancellationToken))
            throw new NetworkException("Forbidden");
    }

    private static long ProfileSize(NetworkProfileRecord profile) => profile.Payload is null ? 0 :
        profile.Payload.LongLength + (profile.Locator?.LongLength ?? 0) + (profile.ProofHash?.LongLength ?? 0) +
        profile.Devices.Sum(x => 16L + x.PublicKey.Length + x.Envelope.Length);

    private static NetworkProfileStateDto ToState(NetworkProfileRecord profile, Guid deviceId) =>
        new(profile.Revision, profile.Generation, profile.Deleted, profile.Payload is null ? null : profile.UpdatedAt, profile.LastRequestId,
            (NetworkDeviceKeyDto[])[.. profile.Devices.Select(x => new NetworkDeviceKeyDto(x.DeviceId, [.. x.PublicKey]))],
            profile.Devices.SingleOrDefault(x => x.DeviceId == deviceId)?.Envelope is { Length: > 0 } key ? [.. key] : null);

    private static NetworkContributionStateDto ToContributionState(NetworkContributionRecord record) =>
        new(record.Revision, record.Participating, record.DecisionRevision, record.LastRequestId,
            record.Participating ? [.. record.Digest] : null);

    private async Task RequireGrowthAsync(NetworkSettings options, long delta, CancellationToken cancellationToken)
    {
        if (spaceAdmission is not null && !await spaceAdmission.AllowsGrowthAsync(cancellationToken))
            throw new NetworkException("StorageDiskLow");
        if (delta > options.QuotaBytes - options.UsedBytes) throw new NetworkException("NetworkQuotaExceeded");
    }

    private async Task<NetworkSettings> RequireWritableAsync(bool recommendations, CancellationToken token)
    {
        if (!await database.ServerSettings.AsNoTracking().AnyAsync(server => server.SetupCompleted, token))
            throw new NetworkException("NetworkDisabled");
        var settings = await GetNetworkSettingsAsync(token);
        if (!settings.Enabled || !(recommendations ? settings.Recommendations : settings.Profiles))
            throw new NetworkException("NetworkDisabled");
        return settings;
    }

    private async Task EnsureReadableAsync(CancellationToken cancellationToken, bool recommendations = false)
    {
        var server = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        var settings = await GetNetworkSettingsAsync(cancellationToken, tracked: false);
        if (!server.SetupCompleted || !settings.Enabled || recommendations && !settings.Recommendations ||
            !recommendations && !settings.Profiles) throw new NetworkException("NetworkDisabled");
    }

    private async Task ExpireIfInactiveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var settings = await GetNetworkSettingsAsync(cancellationToken, tracked: false);
        var user = await database.Users.AsNoTracking().Where(x => x.Id == userId)
            .Select(x => new { x.LastSeenAt, x.JoinedAt }).SingleOrDefaultAsync(cancellationToken);
        if (user is null) return;
        var last = user.LastSeenAt ?? user.JoinedAt;
        var now = Now;
        if (last is null || last > settings.Cutoff(now)) return;
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        if (await ExpireUnderLockAsync(userId, now, cancellationToken))
            await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    private async Task RejectExpiredWriteAsync(Guid userId, NetworkSettings settings, CancellationToken token)
    {
        // The authenticated user row and the singleton are already locked. Commit the fence even when rejecting
        // a delayed pre-expiry request: rolling it back would allow replay to acknowledge the old generation.
        var now = Now;
        var activity = await database.Users.AsNoTracking().Where(x => x.Id == userId)
            .Select(x => x.LastSeenAt ?? x.JoinedAt).SingleAsync(token);
        if (!activity.HasValue || activity.Value > settings.Cutoff(now) ||
            !await ExpireUserBeforeActivityAsync(userId, activity.Value, now, token)) return;
        await database.SaveChangesAsync(token);
        await database.Database.CommitTransactionAsync(token);
        throw new NetworkException("NetworkConflict");
    }

    private async Task<bool> ExpireUnderLockAsync(Guid userId, DateTimeOffset now, CancellationToken token)
    {
        await SessionMutationAccess.LockUsersAsync(database, [userId], token);
        var activity = await database.Users.AsNoTracking().Where(x => x.Id == userId)
            .Select(x => x.LastSeenAt ?? x.JoinedAt).SingleOrDefaultAsync(token);
        return activity.HasValue && await ExpireUserBeforeActivityAsync(userId, activity.Value, now, token);
    }

    internal async Task<bool> ExpireUserBeforeActivityAsync(Guid userId, DateTimeOffset previousActivity,
        DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        var settings = await GetNetworkSettingsAsync(cancellationToken);
        if (previousActivity > settings.Cutoff(observedAt)) return false;
        var changed = false;
        var profile = await database.Set<NetworkProfileRecord>().Include(x => x.Devices)
            .SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        var contribution = await database.Set<NetworkContributionRecord>().Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (profile is { Deleted: false, Payload: not null })
        {
            changed = true;
            settings.AdjustProfileUsage(-ProfileSize(profile), -1);
            profile.Payload = null; profile.Locator = null; profile.ProofHash = null;
            // Retention removes every recovery credential and encrypted key. The signed, fixed-size public
            // enrollment of a live installation is still needed to address the next generation to it.
            foreach (var registration in profile.Devices) registration.Envelope = [];
            profile.Revision = checked(profile.Revision + 1);
            profile.LastRequestId = null; profile.UpdatedAt = null;
        }
        if (contribution is not { SizeBytes: > 0 }) return changed;

        changed = true;
        settings.AdjustRecommendationUsage(-contribution.SizeBytes);
        contribution.Entries.Clear();
        contribution.SizeBytes = 0;
        contribution.Revision = checked(contribution.Revision + 1); contribution.LastRequestId = null;
        contribution.Digest = SHA256.HashData([]);
        return changed;
    }

    internal async Task RemoveUserDataAsync(Guid userId, CancellationToken cancellationToken)
    {
        var settings = await GetNetworkSettingsAsync(cancellationToken);
        var profile = await database.Set<NetworkProfileRecord>().Include(x => x.Devices)
            .SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        var contribution = await database.Set<NetworkContributionRecord>().Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (profile is { Deleted: false, Payload: not null }) settings.AdjustProfileUsage(-ProfileSize(profile), -1);
        if (contribution is { SizeBytes: > 0 }) settings.AdjustRecommendationUsage(-contribution.SizeBytes);
        if (profile is not null) database.Remove(profile);
        if (contribution is not null) database.Remove(contribution);
        await database.ProfileDecorationExpirations.Where(x => x.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Serializes retention, options and quota changes on the same row. SQLite already holds the writer lease.</summary>
    internal static async Task LockSettingsAsync(RokatDbContext database, CancellationToken cancellationToken)
    {
        if (database.Database.CurrentTransaction is not null && !database.Database.IsSqlite())
            await database.NetworkSettings.Where(x => x.Id == 1)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.UsedBytes, row => row.UsedBytes), cancellationToken);
    }

    private async Task<NetworkSettings> GetNetworkSettingsAsync(CancellationToken cancellationToken, bool tracked = true)
    {
        if (tracked) await LockSettingsAsync(database, cancellationToken);
        var settings = tracked
            ? await database.NetworkSettings.SingleOrDefaultAsync(x => x.Id == 1, cancellationToken)
            : await database.NetworkSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (settings is not null) return settings;
        if (tracked && database.NetworkSettings.Local.FirstOrDefault(x => x.Id == 1) is { } pending) return pending;
        settings = new NetworkSettings();
        if (tracked) database.NetworkSettings.Add(settings);
        return settings;
    }

    private static NetworkOptionsDto ToOptions(NetworkSettings x) => new(x.Enabled, x.Profiles, x.Recommendations,
        x.Publication, x.QuotaBytes, x.Categories, x.Tags, x.Language, x.Description);
    private static NetworkSettingsDto ToDto(NetworkSettings x, Rokat.Domain.Operations.ServerSettings server) =>
        new(server.InstanceId, x.Revision, ToOptions(x), x.ProfileBytes, x.RecommendationBytes, x.CopyCount,
            x.RetentionDays, server.ServerPasswordHash is not null, null);
}
