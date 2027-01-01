using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using HardwarePolicy = Rokat.Contracts.Security.HardwareFingerprintPolicy;

namespace Rokat.Infrastructure.Security;

/// <summary>Persists protected ban rules and session evidence through provider-neutral EF Core queries.</summary>
public sealed class EfBanStore(
    RokatDbContext database,
    IFingerprintProtection protection,
    TimeProvider? timeProvider = null)
    : IBanAdmission, ISessionFingerprintRecorder, IBanManagement, IProfileDeviceHistory,
        ISessionTechnicalInfoReader
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly FingerprintCanonicalizer _canonicalizer = new();
    private const string RecordedIpMarker = "recorded-ip";

    public async Task<BanCheckResult> CheckAsync(BanRequestContext context, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.UserId is { } userId)
        {
            var profileBan = await (
                    from fingerprint in database.BanFingerprints.AsNoTracking()
                    where fingerprint.UserId == userId && fingerprint.Kind == BanFingerprintKind.Profile
                    join rule in ActiveRules(now) on fingerprint.BanRuleId equals rule.Id
                    select new BanCheckResult(true, rule.ExpiresAt))
                .FirstOrDefaultAsync(cancellationToken);
            if (profileBan is not null) return profileBan;
        }

        var sessionEvidence = context.AuthSessionId is { } sessionId
            ? await database.SessionFingerprints.AsNoTracking().Include(x => x.HwidComponents)
                .SingleOrDefaultAsync(x => x.AuthSessionId == sessionId && x.UserId == context.UserId,
                    cancellationToken)
            : null;
        var ipIndex = context.IpAddress is { } ipAddress
            ? protection.ComputeIndex(IpAddressCanonicalizer.CanonicalIp(ipAddress))
            : null;
        var recordedIpIndex = sessionEvidence?.IpIndex;
        if (ipIndex is not null || recordedIpIndex is not null)
        {
            var ipBan = await (
                    from fingerprint in database.BanFingerprints.AsNoTracking()
                    where fingerprint.Kind == BanFingerprintKind.Ip &&
                          (fingerprint.Index == ipIndex || fingerprint.Index == recordedIpIndex)
                    join rule in ActiveRules(now) on fingerprint.BanRuleId equals rule.Id
                    select new BanCheckResult(true, rule.ExpiresAt))
                .FirstOrDefaultAsync(cancellationToken);
            if (ipBan is not null) return ipBan;
        }

        var components = CanonicalComponents(context.HardwareFingerprint)
            .ToDictionary(x => x.WireName, ComputeComponentIndex, StringComparer.Ordinal);
        if (components.Count == 0 && sessionEvidence is not null)
            components = sessionEvidence.HwidComponents.ToDictionary(x => x.Kind, x => x.Index, StringComparer.Ordinal);
        if (components.Count == 0) return BanCheckResult.Allowed;

        IQueryable<Guid>? candidateFingerprintIds = null;
        foreach (var (kind, index) in components)
        {
            var matches = database.HwidComponents.AsNoTracking()
                .Where(x => x.Kind == kind && x.Index == index)
                .Select(x => x.BanFingerprintId);
            candidateFingerprintIds =
                candidateFingerprintIds is null ? matches : candidateFingerprintIds.Union(matches);
        }

        // Keep joins driven by indexed component candidates. Filtering type or activity here makes
        // SQLite start from all bans; validate the freshly projected flags after reading candidates.
        var candidates = await (
                from fingerprintId in candidateFingerprintIds!
                join fingerprint in database.BanFingerprints.AsNoTracking() on fingerprintId equals fingerprint.Id
                join rule in database.BanRules.AsNoTracking() on fingerprint.BanRuleId equals rule.Id
                join component in database.HwidComponents.AsNoTracking() on fingerprint.Id equals component
                    .BanFingerprintId
                select new
                {
                    FingerprintId = fingerprint.Id,
                    FingerprintKind = fingerprint.Kind,
                    rule.ExpiresAt,
                    rule.RevokedAt,
                    component.Kind,
                    component.Index
                })
            .ToListAsync(cancellationToken);
        foreach (var fingerprint in candidates.GroupBy(x => x.FingerprintId))
        {
            var rule = fingerprint.First();
            if (rule.FingerprintKind != BanFingerprintKind.Hwid || rule.RevokedAt is not null || rule.ExpiresAt <= now)
                continue;
            if (MatchesHardware(fingerprint.ToDictionary(x => x.Kind, x => x.Index, StringComparer.Ordinal),
                    components))
                return new BanCheckResult(true, rule.ExpiresAt);
        }

        return BanCheckResult.Allowed;
    }

    public async Task RecordAsync(Guid authSessionId, Guid userId, BanRequestContext context,
        DateTimeOffset capturedAt, CancellationToken cancellationToken = default)
    {
        await LockProfileAsync(userId, cancellationToken);
        var ban = await CheckAsync(context with { UserId = userId }, capturedAt, cancellationToken);
        if (ban.IsBanned) throw new BannedException(ban.ExpiresAt);
        var components = CanonicalComponents(context.HardwareFingerprint).ToArray();
        Guid? profileDeviceId = null;
        if (components.Length > 0)
        {
            var identity = new StringBuilder("profile-device-v2\n");
            foreach (var component in components)
                identity.Append(component.WireName).Append('=').Append(component.Value).Append('\n');
            var index = protection.ComputeIndex(identity.ToString());
            var current = components.ToDictionary(component => component.WireName, ComputeComponentIndex,
                StringComparer.Ordinal);
            var known = await database.ProfileDevices.Include(device => device.Components)
                .Where(device => device.UserId == userId).ToListAsync(cancellationToken);
            var device = known.Select(item => new
            {
                Device = item,
                Match = HardwarePolicy.CompareIndexed(current,
                        item.Components.ToDictionary(component => component.Kind, component => component.Index,
                            StringComparer.Ordinal))
            })
                .Where(item => item.Match.IsMatch).OrderByDescending(item => item.Device.FingerprintIndex == index)
                .ThenByDescending(item => item.Match.MatchingComponents).ThenBy(item => item.Match.ComparedComponents)
                .ThenBy(item => item.Device.Id).Select(item => item.Device).FirstOrDefault();
            if (device is null)
            {
                var deviceId = Guid.NewGuid();
                device = new ProfileDevice(deviceId, userId, (int)context.HardwareFingerprint.Platform, index,
                    capturedAt, components.Select(component => new ProfileDeviceComponent(Guid.NewGuid(), deviceId,
                        component.WireName, ComputeComponentIndex(component),
                        protection.ProtectForDisplay(component.Value!))));
                database.ProfileDevices.Add(device);
            }
            // Keep the first observation as the baseline; repeated tolerated replacements must not drift to a different PC.
            else
            {
                device.Observe(capturedAt);
            }

            profileDeviceId = device.Id;
        }

        var snapshot = await database.SessionFingerprints
            .Include(x => x.HwidComponents)
            .SingleOrDefaultAsync(x => x.AuthSessionId == authSessionId, cancellationToken);
        var ipIndex = context.IpAddress is null
            ? null
            : protection.ComputeIndex(IpAddressCanonicalizer.CanonicalIp(context.IpAddress));
        if (snapshot is null)
        {
            snapshot = new SessionFingerprint(authSessionId, userId, ipIndex, capturedAt, context.ClientVersion);
            await database.SessionFingerprints.AddAsync(snapshot, cancellationToken);
        }
        else
        {
            database.SessionFingerprintComponents.RemoveRange(snapshot.HwidComponents);
        }

        var observed = components.Select(component => new SessionFingerprintComponent(Guid.NewGuid(), authSessionId,
            component.WireName, ComputeComponentIndex(component))).ToArray();
        // Register replacement keys explicitly before relationship fixup to preserve insertion semantics.
        database.SessionFingerprintComponents.AddRange(observed);
        // Missing optional hardware evidence does not prove that this still-live session left its known device.
        snapshot.Observe(ipIndex, observed, profileDeviceId ?? snapshot.ProfileDeviceId, context.ClientVersion,
            capturedAt);
    }

    public async Task<IReadOnlyList<SessionTechnicalInfoSnapshot>> ListSessionsAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await database.SessionFingerprints.AsNoTracking()
            .Where(snapshot => snapshot.UserId == userId)
            .OrderByDescending(snapshot => snapshot.ObservedAt)
            .ThenBy(snapshot => snapshot.AuthSessionId)
            .Select(snapshot => new SessionTechnicalInfoSnapshot(snapshot.AuthSessionId,
                snapshot.ProfileDeviceId, snapshot.ClientVersion))
            .ToListAsync(cancellationToken);
    }

    private async Task LockProfileAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (database.ChangeTracker.Entries<User>()
            .Any(entry => entry.State == EntityState.Added && entry.Entity.Id == userId)) return;
        // A database row lock coordinates observations and bans across independent request scopes.
        await database.Users.Where(user => user.Id == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.LastSeenAt, user => user.LastSeenAt),
                cancellationToken);
    }

    public async Task<IReadOnlyList<ProfileDeviceSnapshot>> ListDevicesAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (!await database.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            throw new ConnectionSecurityException("The profile was not found.", "NotFound");
        var devices = await database.ProfileDevices.AsNoTracking().Include(x => x.Components)
            .Where(x => x.UserId == userId).OrderByDescending(x => x.LastSeenAt).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var activeHardware = await database.BanFingerprints.AsNoTracking().Include(x => x.HwidComponents)
            .Where(x => x.Kind == BanFingerprintKind.Hwid && database.BanRules.Any(rule => rule.Id == x.BanRuleId
                && rule.RevokedAt == null && (rule.ExpiresAt == null || rule.ExpiresAt > now)))
            .ToListAsync(cancellationToken);
        return (ProfileDeviceSnapshot[])[.. devices.Select(device => new ProfileDeviceSnapshot(device.Id, device.Platform, device.FirstSeenAt,
            device.LastSeenAt,
            SupportedDeviceComponents(device).ToDictionary(x => x.Kind,
                x => protection.UnprotectForDisplay(x.ProtectedValue), StringComparer.Ordinal),
            activeHardware.Any(rule => MatchesHardware(
                rule.HwidComponents.ToDictionary(x => x.Kind, x => x.Index, StringComparer.Ordinal),
                device.Components.ToDictionary(x => x.Kind, x => x.Index, StringComparer.Ordinal)))))];
    }

    private static bool MatchesHardware(IReadOnlyDictionary<string, string> rule,
        IReadOnlyDictionary<string, string> current)
    {
        return HardwarePolicy.CompareIndexed(current, rule).IsMatch;
    }

    private static bool SameDeviceSelection(List<ProfileDevice> selected,
        List<ProfileDevice> refreshed)
    {
        if (selected.Count != refreshed.Count) return false;
        for (var index = 0; index < selected.Count; index++)
        {
            var original = selected[index];
            var current = refreshed[index];
            if (original.Id != current.Id || original.UserId != current.UserId || original.Platform != current.Platform)
                return false;
            var originalComponents = SupportedDeviceComponents(original).ToDictionary(x => x.Kind, x => x.Index,
                StringComparer.Ordinal);
            var currentComponents = SupportedDeviceComponents(current).ToDictionary(x => x.Kind, x => x.Index,
                StringComparer.Ordinal);
            if (originalComponents.Count != currentComponents.Count ||
                originalComponents.Any(pair => !currentComponents.TryGetValue(pair.Key, out var value) ||
                                               value != pair.Value))
                return false;
        }

        return true;
    }

    private static IEnumerable<ProfileDeviceComponent> SupportedDeviceComponents(ProfileDevice device)
    {
        return device.Components.Where(component =>
            HardwarePolicy.IsSupported(HardwarePolicy.ParseKind(component.Kind)));
    }

    public async Task<IReadOnlyList<BanSnapshot>> ListAsync(CancellationToken cancellationToken = default)
    {
        var rules = await database.BanRules.AsNoTracking().ToListAsync(cancellationToken);
        var fingerprints = await database.BanFingerprints.AsNoTracking()
            .Include(x => x.HwidComponents).ToListAsync(cancellationToken);
        var byRule = fingerprints.ToLookup(x => x.BanRuleId);
        var names = await database.Users.AsNoTracking()
            .ToDictionaryAsync(user => user.Id, user => user.DisplayName, cancellationToken);
        var deviceOwners = await database.ProfileDevices.AsNoTracking()
            .ToDictionaryAsync(device => device.Id, device => device.UserId, cancellationToken);
        return (BanSnapshot[])[.. rules.Select(rule =>
        {
            var snapshot = ToSnapshot(rule, byRule[rule.Id]);
            var ownerId = snapshot.UserId ?? snapshot.Devices
                .Select(device => device.ProfileDeviceId is { } id && deviceOwners.TryGetValue(id, out var profileOwnerId)
                    ? (Guid?)profileOwnerId
                    : null).FirstOrDefault(id => id is not null);
            return snapshot with
            {
                DisplayName = ownerId is { } owner ? names.GetValueOrDefault(owner) : null,
                Reason = rule.Reason
            };
        })];
    }

    public async Task<BanSnapshot?> GetAsync(Guid banId, CancellationToken cancellationToken = default)
    {
        var rule = await database.BanRules.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == banId, cancellationToken);
        if (rule is null) return null;
        var fingerprints = await database.BanFingerprints.AsNoTracking().Include(value => value.HwidComponents)
            .Where(value => value.BanRuleId == banId).ToArrayAsync(cancellationToken);
        var snapshot = ToSnapshot(rule, fingerprints);
        var ownerId = snapshot.UserId;
        if (ownerId is null)
        {
            var deviceIds = snapshot.Devices.Select(device => device.ProfileDeviceId).OfType<Guid>().ToArray();
            var owners = await database.ProfileDevices.AsNoTracking().Where(value => deviceIds.Contains(value.Id))
                .ToDictionaryAsync(value => value.Id, value => value.UserId, cancellationToken);
            ownerId = snapshot.Devices.Select(device => device.ProfileDeviceId)
                .FirstOrDefault(id => id is { } value && owners.ContainsKey(value)) is { } matchedDeviceId
                ? owners[matchedDeviceId]
                : null;
        }
        if (ownerId is null) return snapshot with { Reason = rule.Reason };
        var displayName = await database.Users.AsNoTracking().Where(value => value.Id == ownerId)
            .Select(value => value.DisplayName).SingleOrDefaultAsync(cancellationToken);
        return snapshot with { DisplayName = displayName, Reason = rule.Reason };
    }

    public async Task<BanManagementResult> CreateAsync(CreateBanCommand command, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.RequestId == Guid.Empty) throw new ArgumentException("RequestId is required.", nameof(command));
        var selection = new BanTargetSelection(command.UserId, command.IpAddress,
            command.HardwareFingerprint is not null,
            command.IncludeAllDevices, command.DeviceId);
        var payloadHash = CommandHash(command);
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await SessionMutationAccess.LockBanCommandsAsync(database, cancellationToken);
        if (command.ActorSessionId is not { } actorSessionId || command.ActorId is not { } actorId)
            throw new SessionRevokedException();
        var actorCandidate = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(
            session => session.Id == actorSessionId && session.UserId == actorId, cancellationToken);
        if (actorCandidate is null || !actorCandidate.IsUsable(_clock.GetUtcNow()))
            throw new SessionRevokedException();
        var initialPermissions = await new SqliteChannelAuthorizationStore(database)
            .GetServerPermissionsAsync(actorId, cancellationToken);
        var initiallyCreator = await database.ServerSettings.AsNoTracking()
            .AnyAsync(settings => settings.CreatorUserId == actorId, cancellationToken);
        if (!initialPermissions.HasFlag(ChannelPermission.BanMembers) ||
            (!initiallyCreator && !selection.AllowsMember(actorId, initialPermissions)))
            throw new ConnectionSecurityException("Member banning is not permitted.", "Forbidden");
        var existingReceipt = await database.BanCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == command.RequestId, cancellationToken);
        if (existingReceipt is not null)
        {
            var existingRule = await database.BanRules.AsNoTracking()
                                   .SingleOrDefaultAsync(x => x.Id == existingReceipt.BanId, cancellationToken)
                               ?? throw new ConnectionSecurityException("The ban receipt is invalid.", "InternalError");
            var replayProfiles = command.UserId is { } replayTarget ? new[] { actorId, replayTarget } : [actorId];
            await SessionMutationAccess.LockUsersAsync(database, replayProfiles, cancellationToken);
            await SessionMutationAccess.LockSessionRowsAsync(database, [(actorId, actorSessionId)], cancellationToken);
            var replayActor = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(
                session => session.Id == actorSessionId && session.UserId == actorId, cancellationToken);
            if (replayActor is null || !replayActor.IsUsable(_clock.GetUtcNow()))
                throw new SessionRevokedException();
            var replayPermissions = await new SqliteChannelAuthorizationStore(database)
                .GetServerPermissionsAsync(actorId, cancellationToken);
            var replayCreator = await database.ServerSettings.AsNoTracking()
                .AnyAsync(settings => settings.CreatorUserId == actorId, cancellationToken);
            if (!replayPermissions.HasFlag(ChannelPermission.BanMembers) ||
                (!replayCreator && !selection.AllowsMember(actorId, replayPermissions)))
                throw new ConnectionSecurityException("Member banning is not permitted.", "Forbidden");
            if (command.UserId is { } protectedReplayTarget)
                await new AdministrationProtection(database).RequireAsync(actorId, protectedReplayTarget,
                    ct: cancellationToken);
            if (!string.Equals(existingReceipt.Operation, "CreateBan", StringComparison.Ordinal)
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(existingReceipt.PayloadHash), Encoding.ASCII.GetBytes(payloadHash)))
                throw new ConnectionSecurityException("The request id was already used for another command.",
                    "RequestIdConflict");
            return new BanManagementResult(existingRule.Id, existingReceipt.GetRevokedSessionIds(),
                Replayed: true);
        }

        if (command.UserId is { } requestedUserId
            && !await database.Users.AsNoTracking().AnyAsync(x => x.Id == requestedUserId, cancellationToken))
            throw new ConnectionSecurityException("The profile was not found.", "NotFound");

        var selectedDevices = new List<ProfileDevice>();
        if (command.IncludeAllDevices)
        {
            selectedDevices = await database.ProfileDevices.AsNoTracking().Include(x => x.Components)
                .Where(x => x.UserId == command.UserId).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        }
        else if (command.DeviceId is { } deviceId)
        {
            var device = await database.ProfileDevices.AsNoTracking().Include(x => x.Components)
                             .SingleOrDefaultAsync(x => x.Id == deviceId, cancellationToken)
                         ?? throw new ConnectionSecurityException("The device was not found.", "NotFound");
            if (!SupportedDeviceComponents(device).Any())
                throw new ArgumentException("A hardware ban requires at least one valid component.", nameof(command));
            selectedDevices.Add(device);
        }

        var rule = new BanRule(Guid.NewGuid(), now, command.ExpiresAt, command.Reason);
        var fingerprints = new List<BanFingerprint>();
        if (command.UserId is { } userId)
            fingerprints.Add(new BanFingerprint(Guid.NewGuid(), rule.Id, BanFingerprintKind.Profile,
                protection.ComputeIndex(userId.ToString("D")), userId.ToString("D"), userId));

        if (!string.IsNullOrWhiteSpace(command.IpAddress))
        {
            var ip = IpAddressCanonicalizer.CanonicalIp(command.IpAddress);
            fingerprints.Add(new BanFingerprint(Guid.NewGuid(), rule.Id, BanFingerprintKind.Ip,
                protection.ComputeIndex(ip), protection.ProtectForDisplay(ip)));
        }

        var knownIpIndexes = new HashSet<string>(StringComparer.Ordinal);
        if (command.IncludeAllDevices)
        {
            // Session history retains searchable IP indexes, never the raw addresses.
            var capturedIndexes = await database.SessionFingerprints.AsNoTracking()
                .Where(x => x.UserId == command.UserId && x.IpIndex != null)
                .Select(x => x.IpIndex!).Distinct().ToListAsync(cancellationToken);
            knownIpIndexes.UnionWith(capturedIndexes);
            var explicitIpIndex = string.IsNullOrWhiteSpace(command.IpAddress)
                ? null
                : protection.ComputeIndex(IpAddressCanonicalizer.CanonicalIp(command.IpAddress));
            fingerprints.AddRange(knownIpIndexes.Where(index => index != explicitIpIndex).Select(index => new BanFingerprint(Guid.NewGuid(), rule.Id, BanFingerprintKind.Ip,
                    index, protection.ProtectForDisplay(RecordedIpMarker))));
        }

        if (command.HardwareFingerprint is not null)
        {
            var fingerprint = new BanFingerprint(Guid.NewGuid(), rule.Id, BanFingerprintKind.Hwid,
                "hwid", protection.ProtectForDisplay("hwid"),
                hardwarePlatform: (int)command.HardwareFingerprint.Platform);
            foreach (var component in CanonicalComponents(command.HardwareFingerprint))
            {
                if (component.Value is not { } value)
                    throw new InvalidOperationException("A canonical hardware component must have a value.");
                fingerprint.AddHardwareComponent(new HwidComponent(Guid.NewGuid(), fingerprint.Id, component.WireName,
                    protection.ComputeIndex(value), protection.ProtectForDisplay(value)));
            }

            if (fingerprint.HwidComponents.Count == 0)
                throw new ArgumentException("A hardware ban requires at least one valid component.", nameof(command));
            fingerprints.Add(fingerprint);
        }

        foreach (var device in selectedDevices.Where(device => SupportedDeviceComponents(device).Any()))
        {
            var fingerprint = new BanFingerprint(Guid.NewGuid(), rule.Id, BanFingerprintKind.Hwid,
                "hwid", protection.ProtectForDisplay("hwid"), hardwarePlatform: device.Platform,
                profileDeviceId: device.Id);
            foreach (var component in SupportedDeviceComponents(device))
                fingerprint.AddHardwareComponent(new HwidComponent(Guid.NewGuid(), fingerprint.Id, component.Kind,
                    component.Index, component.ProtectedValue));
            fingerprints.Add(fingerprint);
        }

        var protectedTargets = await RequireBanTargetsAsync(fingerprints, actorId, cancellationToken);
        var sessions = await FindMatchingSessionIdsAsync(fingerprints, now, cancellationToken);
        var lockedProfiles = protectedTargets.Append(actorId).Concat(sessions.Select(row => row.UserId))
            .Distinct().ToHashSet();
        await SessionMutationAccess.LockUsersAsync(database, lockedProfiles, cancellationToken);

        if (command.IncludeAllDevices)
        {
            var refreshedIndexes = await database.SessionFingerprints.AsNoTracking()
                .Where(x => x.UserId == command.UserId && x.IpIndex != null)
                .Select(x => x.IpIndex!).Distinct().ToArrayAsync(cancellationToken);
            if (!knownIpIndexes.SetEquals(refreshedIndexes))
                throw new ConnectionSecurityException("Ban targets changed during the request; retry it.", "Conflict");
        }

        var refreshedDevices = command.IncludeAllDevices
            ? await database.ProfileDevices.AsNoTracking().Include(x => x.Components)
                .Where(x => x.UserId == command.UserId).OrderBy(x => x.Id).ToListAsync(cancellationToken)
            : command.DeviceId is { } selectedDeviceId
                ? await database.ProfileDevices.AsNoTracking().Include(x => x.Components)
                    .Where(x => x.Id == selectedDeviceId).ToListAsync(cancellationToken)
                : [];
        if (!SameDeviceSelection(selectedDevices, refreshedDevices))
            throw new ConnectionSecurityException("Ban targets changed during the request; retry it.", "Conflict");

        var refreshedTargets = await RequireBanTargetsAsync(fingerprints, actorId, cancellationToken);
        if (refreshedTargets.Except(lockedProfiles).Any())
            throw new ConnectionSecurityException("Ban targets changed during the request; retry it.", "Conflict");
        sessions = await FindMatchingSessionIdsAsync(fingerprints, now, cancellationToken);
        if (sessions.Any(row => !lockedProfiles.Contains(row.UserId)))
            throw new ConnectionSecurityException("Ban targets changed during the request; retry it.", "Conflict");
        await SessionMutationAccess.LockSessionRowsAsync(database, [(actorId, actorSessionId)], cancellationToken);
        await SessionMutationAccess.LockSessionRowsAsync(database,
            sessions.Select(row => (row.UserId, row.SessionId)), cancellationToken);

        var actor = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(
            session => session.Id == actorSessionId && session.UserId == actorId, cancellationToken);
        if (actor is null || !actor.IsUsable(_clock.GetUtcNow())) throw new SessionRevokedException();
        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetServerPermissionsAsync(actor.UserId, cancellationToken);
        var isCreator = await database.ServerSettings.AsNoTracking()
            .AnyAsync(settings => settings.CreatorUserId == actor.UserId, cancellationToken);
        if (!permissions.HasFlag(ChannelPermission.BanMembers) ||
            (!isCreator && !selection.AllowsMember(actor.UserId, permissions)))
            throw new ConnectionSecurityException("Member banning is not permitted.", "Forbidden");

        await database.BanRules.AddAsync(rule, cancellationToken);
        database.BanFingerprints.AddRange(fingerprints);
        var revokedSessions = new List<Guid>();
        if (sessions.Count != 0)
        {
            var sessionIds = sessions.Select(row => row.SessionId).ToArray();
            var active = await database.AuthSessions.Where(x => sessionIds.Contains(x.Id) && x.RevokedAt == null &&
                                                                  x.AccessExpiresAt > now)
                .OrderBy(x => x.UserId).ThenBy(x => x.Id).ToListAsync(cancellationToken);
            foreach (var session in active)
            {
                session.Revoke(now);
                revokedSessions.Add(session.Id);
            }
        }

        var receipt = new BanCommandReceipt(command.RequestId, "CreateBan", payloadHash, rule.Id, now);
        receipt.SetRevokedSessionIds(revokedSessions);
        database.BanCommandReceipts.Add(receipt);
        database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorId, "User.BanCreated", rule.Id, now));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new BanManagementResult(rule.Id, revokedSessions);
    }

    public async Task<bool> RevokeAsync(RevokeBanCommand command, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (command.RequestId == Guid.Empty || command.BanId == Guid.Empty)
            throw new ArgumentException("Ban identity and RequestId are required.", nameof(command));
        var payloadHash = CommandHash(command);
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await SessionMutationAccess.LockBanCommandsAsync(database, cancellationToken);
        if (command.ActorSessionId is not { } actorSessionId || command.ActorId is not { } actorId)
            throw new SessionRevokedException();
        var actorCandidate = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(
            value => value.Id == actorSessionId && value.UserId == actorId, cancellationToken);
        if (actorCandidate is null || !actorCandidate.IsUsable(_clock.GetUtcNow()))
            throw new SessionRevokedException();
        var fingerprints = await database.BanFingerprints.AsNoTracking().Include(x => x.HwidComponents)
            .Where(x => x.BanRuleId == command.BanId).ToArrayAsync(cancellationToken);
        var targets = await RequireBanTargetsAsync(fingerprints, actorId, cancellationToken);
        var lockedProfiles = targets.Append(actorId).ToHashSet();
        await SessionMutationAccess.LockUsersAsync(database, lockedProfiles, cancellationToken);
        await SessionMutationAccess.LockSessionRowsAsync(database, [(actorId, actorSessionId)], cancellationToken);
        var session = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(
            value => value.Id == actorSessionId && value.UserId == actorId, cancellationToken);
        if (session is null || !session.IsUsable(_clock.GetUtcNow())) throw new SessionRevokedException();
        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetServerPermissionsAsync(session.UserId, cancellationToken);
        if (!permissions.HasFlag(ChannelPermission.BanMembers))
            throw new ConnectionSecurityException("Ban management permission is required.", "Forbidden");
        var isCreator = await database.ServerSettings.AsNoTracking()
            .AnyAsync(settings => settings.CreatorUserId == actorId, cancellationToken);
        if (!isCreator && !fingerprints.Any(x => x is { Kind: BanFingerprintKind.Profile, UserId: not null }))
            throw new ConnectionSecurityException("Only profile bans can be revoked.", "Forbidden");

        var refreshedTargets = await RequireBanTargetsAsync(fingerprints, actorId, cancellationToken);
        if (refreshedTargets.Except(lockedProfiles).Any())
            throw new ConnectionSecurityException("Ban targets changed during the request; retry it.", "Conflict");
        var existingReceipt = await database.BanCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == command.RequestId, cancellationToken);
        if (existingReceipt is not null)
        {
            if (!string.Equals(existingReceipt.Operation, "RevokeBan", StringComparison.Ordinal)
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(existingReceipt.PayloadHash), Encoding.ASCII.GetBytes(payloadHash)))
                throw new ConnectionSecurityException("The request id was already used for another command.",
                    "RequestIdConflict");
            return false;
        }

        var rule = await database.BanRules.SingleOrDefaultAsync(x => x.Id == command.BanId, cancellationToken);
        if (rule is null) throw new ConnectionSecurityException("The ban was not found.", "NotFound");
        var revokedActiveBan = !rule.RevokedAt.HasValue && (rule.ExpiresAt is null || rule.ExpiresAt > now);
        if (!rule.RevokedAt.HasValue) rule.Revoke(now);
        database.BanCommandReceipts.Add(
            new BanCommandReceipt(command.RequestId, "RevokeBan", payloadHash, rule.Id, now));
        database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorId, "User.BanRevoked", rule.Id, now));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return revokedActiveBan;
    }

    private IQueryable<BanRule> ActiveRules(DateTimeOffset now)
    {
        return database.BanRules.AsNoTracking()
            .Where(x => x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now));
    }

    private async Task<HashSet<Guid>> RequireBanTargetsAsync(IReadOnlyCollection<BanFingerprint> fingerprints,
        Guid actorId, CancellationToken ct)
    {
        var targets = fingerprints.Select(x => x.UserId).OfType<Guid>().ToHashSet();
        var ips = fingerprints.Where(x => x.Kind == BanFingerprintKind.Ip).Select(x => x.Index)
            .ToHashSet(StringComparer.Ordinal);
        var hardware = fingerprints.Where(x => x.Kind == BanFingerprintKind.Hwid)
            .Select(x => x.HwidComponents.ToDictionary(c => c.Kind, c => c.Index, StringComparer.Ordinal)).ToArray();
        // Include offline profiles: otherwise a shared IP or device could ban protected staff on their next login.
        if (ips.Count != 0 || hardware.Length != 0)
        {
            var observations = await database.SessionFingerprints.AsNoTracking().Include(x => x.HwidComponents)
                .ToArrayAsync(ct);
            foreach (var observation in observations)
                if ((observation.IpIndex is { } ip && ips.Contains(ip)) || hardware.Any(rule => MatchesHardware(rule,
                        observation.HwidComponents.ToDictionary(c => c.Kind, c => c.Index, StringComparer.Ordinal))))
                    targets.Add(observation.UserId);
        }

        if (hardware.Length > 0)
        {
            var devices = await database.ProfileDevices.AsNoTracking().Include(x => x.Components).ToArrayAsync(ct);
            foreach (var device in devices)
                if (hardware.Any(rule => MatchesHardware(rule,
                        device.Components.ToDictionary(c => c.Kind, c => c.Index, StringComparer.Ordinal))))
                    targets.Add(device.UserId);
        }

        await new AdministrationProtection(database).RequireAllAsync(actorId, targets, ct: ct);
        return targets;
    }

    private async Task<IReadOnlyList<(Guid UserId, Guid SessionId)>> FindMatchingSessionIdsAsync(
        IReadOnlyCollection<BanFingerprint> fingerprints,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var profileIds = fingerprints.Where(x => x.Kind == BanFingerprintKind.Profile)
            .Select(x => x.UserId).OfType<Guid>().ToHashSet();
        var ipIndexes = fingerprints.Where(x => x.Kind == BanFingerprintKind.Ip).Select(x => x.Index)
            .ToHashSet(StringComparer.Ordinal);
        var hwid = fingerprints.Where(x => x.Kind == BanFingerprintKind.Hwid)
            .Select(fingerprint => fingerprint.HwidComponents.ToDictionary(x => x.Kind, x => x.Index,
                StringComparer.Ordinal)).ToArray();
        var activeSessions = database.AuthSessions.AsNoTracking()
            .Where(x => x.RevokedAt == null && x.AccessExpiresAt > now);
        if (ipIndexes.Count == 0 && hwid.Length == 0)
        {
            var matching = await activeSessions.Where(x => profileIds.Contains(x.UserId))
                .Select(x => new { x.UserId, x.Id }).ToArrayAsync(cancellationToken);
            return ((Guid UserId, Guid Id)[])[.. matching.Select(x => (x.UserId, x.Id))];
        }

        var sessions = await activeSessions.Select(x => new { x.UserId, x.Id }).ToListAsync(cancellationToken);
        var sessionIds = sessions.Select(x => x.Id).ToArray();
        var snapshots = await database.SessionFingerprints.AsNoTracking().Include(x => x.HwidComponents)
            .Where(x => Enumerable.Contains(sessionIds, x.AuthSessionId))
            .ToDictionaryAsync(x => x.AuthSessionId, cancellationToken);
        return ((Guid UserId, Guid Id)[])[.. sessions.Where(session =>
        {
            if (profileIds.Contains(session.UserId)) return true;
            if (!snapshots.TryGetValue(session.Id, out var snapshot)) return false;
            if (snapshot.IpIndex is not null && ipIndexes.Contains(snapshot.IpIndex)) return true;
            var current = snapshot.HwidComponents.ToDictionary(x => x.Kind, x => x.Index, StringComparer.Ordinal);
            return hwid.Any(ruleHwid => MatchesHardware(ruleHwid, current));
        }).Select(x => (x.UserId, x.Id))];
    }

    private BanSnapshot ToSnapshot(BanRule rule, IEnumerable<BanFingerprint> fingerprints)
    {
        var list = fingerprints.ToArray();
        var profile = list.FirstOrDefault(x => x.Kind == BanFingerprintKind.Profile)?.UserId;
        var ipFingerprint = list.FirstOrDefault(x => x.Kind == BanFingerprintKind.Ip);
        var ipAddress = ipFingerprint is null ? null : protection.UnprotectForDisplay(ipFingerprint.ProtectedValue);
        if (ipAddress == RecordedIpMarker) ipAddress = null;
        var devices = list.Where(x => x.Kind == BanFingerprintKind.Hwid).Select(fingerprint => new BanDeviceSnapshot(
            fingerprint.Id, fingerprint.ProfileDeviceId, fingerprint.HardwarePlatform,
            fingerprint.HwidComponents.Where(x => HardwarePolicy.IsSupported(HardwarePolicy.ParseKind(x.Kind)))
                .ToDictionary(x => x.Kind, x => protection.UnprotectForDisplay(x.ProtectedValue),
                    StringComparer.Ordinal))).ToArray();
        return new BanSnapshot(rule.Id, profile,
                rule.ExpiresAt, rule.RevokedAt, ipAddress)
        { Devices = devices, IpAddressCount = list.Count(x => x.Kind == BanFingerprintKind.Ip) };
    }

    private IEnumerable<HardwareComponent> CanonicalComponents(HardwareFingerprint fingerprint)
    {
        return _canonicalizer.Canonicalize(fingerprint).Components;
    }

    private string ComputeComponentIndex(HardwareComponent component)
    {
        return component.Value is { } value
            ? protection.ComputeIndex(value)
            : throw new InvalidOperationException($"Hardware component '{component.WireName}' has no value.");
    }

    private string CommandHash(CreateBanCommand command)
    {
        var builder = new StringBuilder("CreateBan\n");
        builder.Append(command.UserId?.ToString("D")).Append('\n');
        builder.Append(command.IpAddress is null ? string.Empty : IpAddressCanonicalizer.CanonicalIp(command.IpAddress))
            .Append('\n');
        builder.Append(command.ExpiresAt?.ToUniversalTime().ToString("O")).Append('\n');
        builder.Append(command.Reason).Append('\n');
        builder.Append(command.IncludeAllDevices).Append('\n');
        builder.Append(command.DeviceId?.ToString("D")).Append('\n');
        builder.Append((int?)command.HardwareFingerprint?.Platform).Append('\n');
        var components = command.HardwareFingerprint is { } fingerprint ? CanonicalComponents(fingerprint) : [];
        foreach (var component in components)
            builder.Append(component.WireName).Append('=').Append(component.Value).Append('\n');

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string CommandHash(RevokeBanCommand command)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"RevokeBan\n{command.BanId:D}")));
    }
}
