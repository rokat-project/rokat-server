using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Coordinates consent, atomic local installation state and the external operator's proof exchange.</summary>
public sealed partial class EfBotInstallationService(
    RokatDbContext database,
    BotRemoteHttp remote,
    BotInstallationOptions options,
    ITokenDigest digest,
    ITokenGenerator tokens,
    IBotAccessStore access,
    IBotAuthenticationBudget authenticationBudget,
    IBotInteractionService interactions,
    TimeProvider clock) : IBotInstallationService
{
    private static string ServerVersion => typeof(ServerInfoService).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
        .Split('+')[0] ?? "0.0.0";

    public async Task<BotInstallationIntentDto> CreateAsync(Guid administrationSessionId,
        CreateBotInstallationRequest request, CancellationToken ct)
    {
        RequireRequest(request.RequestId);
        var uri = BotRemoteHttp.RequireUrl(request.InstallationUrl);
        var actorId = await ReadAdministratorAsync(administrationSessionId, ct);
        var previous = await database.BotInstallationIntents.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == actorId && x.RequestId == request.RequestId, ct);
        var hash = PayloadHash(request);
        if (previous is not null)
        {
            return previous.RequestHash != hash ? throw Conflict() : IntentDto(previous);
        }

        var download = await remote.FetchManifestAsync(uri.AbsoluteUri, ct);
        var raw = download.Json;
        var origin = Rokat.Contracts.Transport.RokatTransport.Origin(uri).GetLeftPart(UriPartial.Authority);
        var manifest = BotManifestValidation.Read(raw, origin);
        RequireApiVersion(manifest);
        await CheckBotTrustAsync(origin, manifest.ApplicationId, download.Identity, approve: false, ct);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        actorId = await RequireAdministratorAsync(administrationSessionId, ct);
        previous = await database.BotInstallationIntents.SingleOrDefaultAsync(
            x => x.ActorId == actorId && x.RequestId == request.RequestId, ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash) throw Conflict();
            await tx.CommitAsync(ct);
            return IntentDto(previous);
        }

        var instanceId = await database.ServerSettings.Select(x => x.InstanceId).SingleAsync(ct);
        var intent = new BotInstallationIntent(Guid.NewGuid(), request.RequestId, hash, actorId,
            administrationSessionId, instanceId, uri.AbsoluteUri, origin, raw, BotManifestValidation.Hash(raw),
            clock.GetUtcNow(), download.Identity?.PublicKey);
        database.BotInstallationIntents.Add(intent);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return IntentDto(intent, manifest);
    }

    public async Task<BotInstallationIntentDto> GetIntentAsync(Guid administrationSessionId, Guid id,
        CancellationToken ct)
    {
        await ReadAdministratorAsync(administrationSessionId, ct);
        var intent = await database.BotInstallationIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ??
                     throw NotFound();
        return IntentDto(intent);
    }

    public Task<BotInstallationIntentDto> ApproveAsync(Guid administrationSessionId, Guid id,
        ApproveBotInstallationRequest request, CancellationToken ct)
    {
        ServerIdentity? verified = null;
        string? verifiedOrigin = null;
        return AdminMutationAsync(administrationSessionId, request.RequestId, $"Approve:{id:D}", request,
            async actorId =>
            {
                var intent = await IntentAsync(id, ct);
                if (intent.ApplicationOrigin != verifiedOrigin || intent.ObservedIdentityKey != verified?.PublicKey)
                    throw BotRemoteHttp.IdentityConflict();
                var manifest = Manifest(intent.ManifestJson, intent.ApplicationOrigin);
                _ = BotRemoteHttp.RequireUrl(manifest.InstallationEndpoint);
                var cap = await RequireGrantAsync(actorId, manifest, request.Permissions, request.ChannelIds, ct,
                    request.ManageableRoleIds);
                await RequireNamespaceAvailableAsync(request.CommandNamespace, null, intent.Id, ct);
                intent.Approve(request.ExpectedVersion, request.ManifestHash, Serialize(request.Permissions),
                    Serialize(request.ChannelIds),
                    (long)cap, request.DisplayName, request.CommandNamespace, clock.GetUtcNow(),
                    Serialize(request.ManageableRoleIds ?? []));
                await CheckBotTrustAsync(intent.ApplicationOrigin, manifest.ApplicationId, verified, approve: true, ct);
                SqliteAuditWriter.Append(database, actorId, "BotInstallationApproved", id);
                return IntentDto(intent, manifest);
            }, ct, async () =>
            {
                var snapshot = await database.BotInstallationIntents.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw NotFound();
                snapshot.RequireConsent(request.ExpectedVersion, request.ManifestHash, clock.GetUtcNow());
                verified = await VerifyPreviewAsync(snapshot, ct);
                verifiedOrigin = snapshot.ApplicationOrigin;
            });
    }

    public Task<BotInstallationIntentDto> CancelAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, CancellationToken ct)
    {
        return AdminMutationAsync(administrationSessionId, request.RequestId, $"Cancel:{id:D}", request,
            async actorId =>
            {
                var intent = await IntentAsync(id, ct);
                intent.Cancel(request.ExpectedVersion, clock.GetUtcNow());
                SqliteAuditWriter.Append(database, actorId, "BotInstallationCancelled", id);
                return IntentDto(intent);
            }, ct);
    }

    public async Task<IReadOnlyList<BotInstallationDto>> ListAsync(Guid administrationSessionId, CancellationToken ct)
    {
        await ReadAdministratorAsync(administrationSessionId, ct);
        var liveSessions = LiveSessions(clock.GetUtcNow());
        var rows = await (from installation in database.BotInstallations.AsNoTracking()
                          join profile in database.Users.AsNoTracking()
                              on installation.BotProfileId equals profile.Id
                          where installation.State != BotInstallationState.Deleted
                          orderby installation.InstalledAt
                          select new
                          {
                              Installation = installation,
                              profile.DisplayName,
                              profile.ProfileVersion,
                              IsOnline = installation.State == BotInstallationState.Active &&
                                         liveSessions.Any(session =>
                                             session.InstallationId == installation.Id &&
                                             session.AuthorizationGeneration == installation.AuthorizationGeneration)
                          }).ToListAsync(ct);
        return (BotInstallationDto[])[.. rows.Select(row => InstallationDto(row.Installation, row.DisplayName, row.ProfileVersion,
            row.IsOnline))];
    }

    public async Task<BotInstallationDto> GetAsync(Guid administrationSessionId, Guid id, CancellationToken ct)
    {
        await ReadAdministratorAsync(administrationSessionId, ct);
        return await InstallationDtoAsync(await InstallationAsync(id, ct), ct);
    }

    public Task<BotInstallationDto> UpdateAsync(Guid administrationSessionId, Guid id,
        UpdateBotInstallationRequest request, CancellationToken ct)
    {
        ServerIdentity? verified = null;
        return AdminMutationAsync(administrationSessionId, request.RequestId, $"Update:{id:D}", request,
            async actorId =>
            {
                var installation = await InstallationForMutationAsync(id, ct);
                installation.RequireVersion(request.ExpectedVersion);
                var raw = installation.ManifestJson;
                var hash = installation.ManifestHash;
                if (!string.IsNullOrEmpty(request.ManifestHash) && request.ManifestHash != installation.ManifestHash)
                {
                    if (installation.ProposedManifestHash != request.ManifestHash ||
                        installation.ProposedManifestJson is null) throw Conflict();
                    if (verified != await RequireBotTrustAsync(installation.ApplicationOrigin, installation.ApplicationId, ct))
                        throw BotRemoteHttp.IdentityConflict();
                    raw = installation.ProposedManifestJson;
                    hash = request.ManifestHash;
                }

                var manifest = Manifest(raw, installation.ApplicationOrigin);
                if (manifest.ApplicationId != installation.ApplicationId) throw Conflict();
                var cap = await RequireGrantAsync(actorId, manifest, request.Permissions, request.ChannelIds, ct,
                    request.ManageableRoleIds);
                var change = installation.UpdateGrant(raw, hash, Serialize(request.Permissions), Serialize(request.ChannelIds),
                    (long)cap, Serialize(request.ManageableRoleIds ?? []));
                await RecordManifestChangeAsync(installation, change, actorId, ct);
                return await InstallationDtoAsync(installation, ct);
            }, ct, string.IsNullOrEmpty(request.ManifestHash) ? null : async () =>
            {
                var snapshot = await database.BotInstallations.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == id && x.State != BotInstallationState.Deleted, ct)
                    ?? throw NotFound();
                snapshot.RequireVersion(request.ExpectedVersion);
                if (snapshot.ManifestHash == request.ManifestHash) return;
                if (snapshot.ProposedManifestHash != request.ManifestHash) throw Conflict();
                verified = await VerifyInstallationAsync(snapshot, ct);
            });
    }

    public Task<BotInstallationDto> RenameAsync(Guid administrationSessionId, Guid id,
        UpdateBotLocalProfileRequest request, CancellationToken ct)
    {
        return AdminMutationAsync(administrationSessionId, request.RequestId, $"Rename:{id:D}", request,
            async actorId =>
            {
                var installation = await InstallationForMutationAsync(id, ct);
                var profile = await database.Users.SingleAsync(x => x.Id == installation.BotProfileId, ct);
                if (profile.ProfileVersion != request.ExpectedProfileVersion) throw Conflict();
                await RequireNamespaceAvailableAsync(request.CommandNamespace, installation.Id, null, ct);
                installation.RenameNamespace(request.CommandNamespace);
                profile.Rename(request.DisplayName);
                SqliteAuditWriter.Append(database, actorId, "BotProfileChanged", profile.Id);
                return await InstallationDtoAsync(installation, ct);
            }, ct);
    }

    public Task<BotInstallationDto> SetEnabledAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, bool enabled, CancellationToken ct)
    {
        return AdminMutationAsync(administrationSessionId, request.RequestId,
            $"{(enabled ? "Enable" : "Disable")}:{id:D}",
            request, async actorId =>
            {
                var installation = await InstallationForMutationAsync(id, ct);
                installation.RequireVersion(request.ExpectedVersion);
                var previousGeneration = installation.AuthorizationGeneration;
                if (enabled) installation.Enable();
                else installation.Disable();
                if (installation.AuthorizationGeneration != previousGeneration)
                {
                    if (!enabled) await interactions.CancelInstallationAsync(id, ct);
                    await RevokeSessionsAsync(id, ct);
                }
                SqliteAuditWriter.Append(database, actorId, enabled ? "BotEnabled" : "BotDisabled",
                    installation.BotProfileId);
                return await InstallationDtoAsync(installation, ct);
            }, ct);
    }

    public Task<BotInstallationDto> DeleteAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, CancellationToken ct)
    {
        return AdminMutationAsync(administrationSessionId, request.RequestId, $"Delete:{id:D}", request,
            async actorId =>
            {
                var installation = await InstallationForMutationAsync(id, ct);
                installation.RequireVersion(request.ExpectedVersion);
                installation.Delete();
                await interactions.CancelInstallationAsync(id, ct);
                await RevokeSessionsAsync(id, ct);
                foreach (var credential in await database.BotCredentials
                             .Where(x => x.InstallationId == id && x.RevokedAt == null)
                             .ToListAsync(ct)) credential.Revoke(clock.GetUtcNow());
                SqliteAuditWriter.Append(database, actorId, "BotDeleted", installation.BotProfileId);
                await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, ct);
                return await InstallationDtoAsync(installation, ct);
            }, ct);
    }

    public async Task<BotInstallationDto> RefreshManifestAsync(Guid administrationSessionId, Guid id,
        BotInstallationMutationRequest request, CancellationToken ct)
    {
        RequireRequest(request.RequestId);
        var actor = await ReadAdministratorAsync(administrationSessionId, ct);
        var receipt = await ReadReceiptAsync<BotInstallationDto>(actor, request.RequestId, $"Refresh:{id:D}", request, ct);
        if (receipt.Found) return receipt.Value!;
        var current =
            await database.BotInstallations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id && x.State != BotInstallationState.Deleted, ct) ??
            throw NotFound();
        var expected = await RequireBotTrustAsync(current.ApplicationOrigin, current.ApplicationId, ct);
        var raw = (await remote.FetchManifestAsync(current.InstallationUrl, ct, expected)).Json;
        var manifest = BotManifestValidation.Read(raw, current.ApplicationOrigin);
        if (manifest.ApplicationId != current.ApplicationId)
            throw new BotRuleException("BotConfigurationInvalid",
                "A different application must be added as a new installation.");
        return await AdminMutationAsync(administrationSessionId, request.RequestId, $"Refresh:{id:D}", request,
            async actorId =>
            {
                var installation = await InstallationForMutationAsync(id, ct);
                installation.RequireVersion(request.ExpectedVersion);
                await ReceiveManifestAsync(installation, manifest, raw, actorId, ct);
                return await InstallationDtoAsync(installation, ct);
            }, ct);
    }

    private Task ReceiveManifestAsync(BotInstallation installation, BotManifestDto manifest, string raw,
        Guid actorId, CancellationToken ct)
    {
        RequireApiVersion(manifest);
        var change = installation.ReceiveManifest(raw, BotManifestValidation.Hash(raw),
            manifest.RequiredPermissions, manifest.OptionalPermissions);
        return RecordManifestChangeAsync(installation, change, actorId, ct);
    }

    private async Task RecordManifestChangeAsync(BotInstallation installation, BotManifestChange change,
        Guid actorId, CancellationToken ct)
    {
        string action;
        switch (change)
        {
            case BotManifestChange.Unchanged:
                return;
            case BotManifestChange.GrantChanged:
                await interactions.CancelInstallationAsync(installation.Id, ct);
                await RevokeSessionsAsync(installation.Id, ct);
                await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, ct);
                action = "BotGrantChanged";
                break;
            case BotManifestChange.PendingApproval:
                action = "BotConfigurationProposed";
                break;
            case BotManifestChange.Applied:
            default:
                action = "BotConfigurationUpdated";
                break;
        }
        SqliteAuditWriter.Append(database, actorId, action, installation.BotProfileId);
    }

    private async Task<T> AdminMutationAsync<T>(Guid sessionId, Guid requestId, string operation, object payload,
        Func<Guid, Task<T>> action, CancellationToken ct, Func<Task>? verify = null)
    {
        RequireRequest(requestId);
        BotRuleException? rejection = null;
        if (verify is not null)
        {
            var actor = await ReadAdministratorAsync(sessionId, ct);
            var receipt = await ReadReceiptAsync<T>(actor, requestId, operation, payload, ct);
            if (receipt.Found) return receipt.Value!;
            // Keep network I/O outside the write transaction. A concurrent identical request may
            // have committed while we checked the snapshot, even if the service is now unavailable.
            try { await verify(); }
            catch (BotRuleException error) { rejection = error; }
        }
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var actorId = await RequireAdministratorAsync(sessionId, ct);
        var prior = await ReadReceiptAsync<T>(actorId, requestId, operation, payload, ct);
        if (prior.Found)
        {
            await tx.CommitAsync(ct);
            return prior.Value!;
        }

        if (rejection is not null) throw rejection;
        var value = await action(actorId);
        AddReceipt(actorId, requestId, operation, payload, value);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return value;
    }

    private async Task<Guid> ReadAdministratorAsync(Guid sessionId, CancellationToken ct)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var actor = await RequireAdministratorAsync(sessionId, ct);
        await tx.CommitAsync(ct);
        return actor;
    }

    private Task<Guid> RequireAdministratorAsync(Guid sessionId, CancellationToken ct)
    {
        return AdministrationStoreAccess.RequireAsync(database,
            sessionId, ChannelPermission.ManageIntegrations, clock, ct);
    }

    private async Task<ChannelPermission> RequireGrantAsync(Guid actorId, BotManifestDto manifest,
        IReadOnlyList<string> scopes, IReadOnlyList<Guid> channels, CancellationToken ct,
        IReadOnlyList<Guid>? manageableRoleIds = null)
    {
        RequireApiVersion(manifest);
        var cap = BotGrantPolicy.Approve(manifest.RequiredPermissions, manifest.OptionalPermissions, scopes);
        await RequireManageableRolesAsync(actorId, manageableRoleIds, ct);
        if (channels is null || channels.Any(x => x == Guid.Empty) ||
            channels.Count != channels.Distinct().Count())
            throw new BotRuleException("BotGrantInvalid",
                "The requested capabilities and channels do not match the configuration.");
        var authorization = new SqliteChannelAuthorizationStore(database);
        var global = await authorization.GetServerPermissionsAsync(actorId, ct);
        if ((global & cap) != cap)
            throw new BotRuleException("Forbidden", "The administrator cannot grant these capabilities.");
        foreach (var channelId in channels)
        {
            var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct);
            if (channel is null || channel.ArchivedAt is not null)
                throw new BotRuleException("BotGrantInvalid", "Only existing active channels can be approved.");
            var effective = await authorization.GetEffectiveAsync(actorId, channelId, ct);
            var channelCap = Domain.Channels.PermissionEvaluator.RestrictAfk(channel.IsAfk, cap);
            if (!effective.Has(channelCap | ChannelPermission.ViewChannel))
                throw new BotRuleException("Forbidden", "The administrator cannot grant access to this channel.");
        }

        return cap;
    }

    private async Task RequireNamespaceAvailableAsync(string value, Guid? installationId, Guid? intentId,
        CancellationToken ct)
    {
        BotInstallationRules.RequireNamespace(value);
        if (await database.BotInstallations.AnyAsync(
                x => x.Id != installationId && x.State != BotInstallationState.Deleted && x.CommandNamespace == value,
                ct) ||
            await database.BotInstallationIntents.AnyAsync(x =>
                x.Id != intentId && x.State == BotInstallationIntentState.Connecting &&
                x.CommandNamespace == value && x.ExpiresAt > clock.GetUtcNow(), ct))
            throw new BotRuleException("BotNamespaceConflict", "Another installation already uses this command alias.");
    }

    private Task<BotInstallationIntent> IntentAsync(Guid id, CancellationToken ct)
    {
        return GetIntentRowAsync(id, ct);
    }

    private async Task<BotInstallationIntent> GetIntentRowAsync(Guid id, CancellationToken ct)
    {
        return await database.BotInstallationIntents.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw NotFound();
    }

    private async Task<BotInstallation> InstallationAsync(Guid id, CancellationToken ct)
    {
        return await database.BotInstallations.SingleOrDefaultAsync(
            x => x.Id == id && x.State != BotInstallationState.Deleted,
            ct) ?? throw NotFound();
    }

    private async Task<BotInstallation> InstallationForMutationAsync(Guid id, CancellationToken ct)
    {
        var row = await database.BotInstallations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.State != BotInstallationState.Deleted, ct) ?? throw NotFound();
        await SessionMutationAccess.LockUsersAsync(database, [row.BotProfileId], ct);
        await database.BotInstallations.Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version), ct);
        var tracked = database.ChangeTracker.Entries<BotInstallation>().SingleOrDefault(x => x.Entity.Id == id);
        if (tracked is { State: EntityState.Unchanged }) await tracked.ReloadAsync(ct);
        return await InstallationAsync(id, ct);
    }

    private async Task RevokeSessionsAsync(Guid id, CancellationToken ct)
    {
        foreach (var session in await database.BotSessions.Where(x => x.InstallationId == id && x.RevokedAt == null)
                     .ToListAsync(ct)) session.Revoke(clock.GetUtcNow());
    }

    private static int RequireApiVersion(BotManifestDto manifest, IReadOnlyList<int>? runtimeVersions = null)
    {
        if (runtimeVersions is not null && !BotApiVersions.IsValid(runtimeVersions))
            throw new BotRuleException("InvalidRequest",
                "Supported bot API versions must be unique positive integers.");
        var versions = runtimeVersions is null
            ? manifest.SupportedApiVersions
            : (int[])[.. manifest.SupportedApiVersions.Intersect(runtimeVersions)];
        return BotApiVersions.Select(versions, BotApiVersions.Supported) ??
               throw new BotRuleException("BotApiVersionUnsupported", "The bot and server have no common API version.");
    }

    private BotManifestDto Manifest(string json, string origin)
    {
        // Stored consent must stay readable/removable after the operator switches the HTTP testing option off.
        // Every new external fetch and submitted configuration still uses the current transport setting.
        return BotManifestValidation.Read(json, origin);
    }

    private static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, BotManifestValidation.Json);
    }

    private static string PayloadHash(object value)
    {
        return BotManifestValidation.Hash(Serialize(value));
    }

    private static void RequireRequest(Guid requestId)
    {
        if (requestId == Guid.Empty) throw new BotRuleException("InvalidRequest", "A request identifier is required.");
    }

    private static BotRuleException Conflict()
    {
        return new BotRuleException("Conflict", "The request conflicts with the current state or a previous payload.");
    }

    private static BotRuleException NotFound()
    {
        return new BotRuleException("BotInstallationNotFound", "The bot installation was not found.");
    }

    private async Task<(bool Found, T? Value)> ReadReceiptAsync<T>(Guid actorId, Guid requestId, string operation,
        object payload, CancellationToken ct)
    {
        var receipt =
            await database.BotCommandReceipts.SingleOrDefaultAsync(
                x => x.ActorId == actorId && x.RequestId == requestId, ct);
        if (receipt is null) return (false, default);
        if (receipt.Operation != operation || receipt.PayloadHash != PayloadHash(payload)) throw Conflict();
        if (receipt.ExpiresAt < clock.GetUtcNow())
            throw new BotRuleException("BotReceiptExpired",
                "The retry receipt expired. Read the current state before retrying.");
        return (true, JsonSerializer.Deserialize<T>(receipt.ResponseJson, BotManifestValidation.Json));
    }

    private void AddReceipt<T>(Guid actorId, Guid requestId, string operation, object payload, T response)
    {
        database.BotCommandReceipts.Add(new BotCommandReceipt(actorId, requestId, operation, PayloadHash(payload),
            Serialize(response), clock.GetUtcNow()));
    }

    private BotInstallationIntentDto IntentDto(BotInstallationIntent intent, BotManifestDto? manifest = null)
    {
        return new BotInstallationIntentDto(intent.Id,
            intent.ExpiresAt <= clock.GetUtcNow() &&
            intent.State is BotInstallationIntentState.PendingConsent or BotInstallationIntentState.Connecting
                ? "Expired"
                : intent.State.ToString(), intent.ApplicationOrigin,
            manifest ?? Manifest(intent.ManifestJson, intent.ApplicationOrigin),
            intent.ManifestHash, intent.ExpiresAt, intent.Version, intent.InstallationId, intent.ErrorCode,
            intent.DisplayName, intent.CommandNamespace);
    }

    private async Task<BotInstallationDto> InstallationDtoAsync(BotInstallation installation, CancellationToken ct)
    {
        var profile = await database.Users.SingleAsync(x => x.Id == installation.BotProfileId, ct);
        var online = installation.State == BotInstallationState.Active &&
                     await LiveSessions(clock.GetUtcNow()).AnyAsync(x => x.InstallationId == installation.Id &&
                         x.AuthorizationGeneration == installation.AuthorizationGeneration, ct);
        return InstallationDto(installation, profile.DisplayName, profile.ProfileVersion, online);
    }

    private IQueryable<BotSession> LiveSessions(DateTimeOffset now) => database.BotSessions.Where(session =>
        session.RevokedAt == null && session.ExpiresAt > now && session.ApplicationLeaseExpiresAt > now);

    private BotInstallationDto InstallationDto(BotInstallation installation, string displayName, long profileVersion,
        bool online)
    {
        return new BotInstallationDto(installation.Id, installation.BotProfileId, displayName,
            installation.CommandNamespace, installation.ApplicationOrigin,
            Manifest(installation.ManifestJson, installation.ApplicationOrigin),
            JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? [],
            JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? [],
            installation.State.ToString(), installation.Version, profileVersion,
            installation.InstalledBy,
            installation.InstalledAt, installation.LastActivityAt, online,
            installation.ProposedManifestJson is { } proposal
                ? Manifest(proposal, installation.ApplicationOrigin)
                : null, installation.ProposedManifestHash,
            JsonSerializer.Deserialize<Guid[]>(installation.ManageableRoleIdsJson) ?? []);
    }
}
