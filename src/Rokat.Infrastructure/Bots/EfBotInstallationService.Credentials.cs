using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Bots;

public sealed partial class EfBotInstallationService
{
    public async Task<BotInstallationExchangeResponse> ExchangeAsync(Guid id, BotInstallationExchangeRequest request,
        CancellationToken ct)
    {
        RequireRequest(request.RequestId);
        RequireSecret(request.Secret);
        if (request.CredentialId == Guid.Empty || string.IsNullOrEmpty(request.CodeVerifier) ||
            request.CodeVerifier.Length is < 43 or > 128 ||
            request.CodeVerifier.Any(ch =>
                !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_' and not '.' and not '~'))
            throw InvalidCredentials();
        await using var tx = await database.BeginChannelMutationAsync(ct);
        // Serialize all finalizations with consent/cancellation before creating any profile or credential.
        await database.ServerSettings.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, x => x.Name), ct);
        var intent = await IntentAsync(id, ct);
        if (request.InstanceId != intent.InstanceId) throw InvalidCredentials();
        var proof = PayloadHash(request);
        if (intent.State == BotInstallationIntentState.Completed)
        {
            if (intent.ReceiptExpiresAt <= clock.GetUtcNow() || intent.ExchangeProofHash != proof ||
                intent.InstallationId is not { } oldId) throw InvalidCredentials();
            var old = await database.BotInstallations.AsNoTracking().SingleAsync(x => x.Id == oldId, ct);
            await tx.CommitAsync(ct);
            return new BotInstallationExchangeResponse(intent.InstanceId, old.Id, old.BotProfileId,
                request.CredentialId,
                intent.ReceiptExpiresAt!.Value);
        }

        intent.RequireLive(clock.GetUtcNow());
        if (intent.State != BotInstallationIntentState.Connecting || intent.CodeChallenge is null)
            throw new BotRuleException("AuthorizationPending",
                "The approved external challenge has not been recorded yet.");
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(request.CodeVerifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (intent.RemoteRequestId != request.RemoteRequestId ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge),
                Encoding.ASCII.GetBytes(intent.CodeChallenge))) throw InvalidCredentials();
        var actorId = await RequireAdministratorAsync(intent.AdministrationSessionId, ct);
        if (actorId != intent.ActorId) throw InvalidCredentials();
        var manifest = Manifest(intent.ManifestJson, intent.ApplicationOrigin);
        var scopes = JsonSerializer.Deserialize<string[]>(intent.PermissionsJson) ?? [];
        var channels = JsonSerializer.Deserialize<Guid[]>(intent.ChannelsJson) ?? [];
        var cap = await RequireGrantAsync(actorId, manifest, scopes, channels, ct,
            JsonSerializer.Deserialize<Guid[]>(intent.ManageableRoleIdsJson) ?? []);
        await RequireNamespaceAvailableAsync(intent.CommandNamespace!, null, intent.Id, ct);
        if (await database.BotCredentials.AnyAsync(x => x.Id == request.CredentialId, ct)) throw Conflict();
        var installationId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var installation = new BotInstallation(installationId, profileId, intent.InstallationUrl,
            intent.ApplicationOrigin, manifest.ApplicationId, intent.ManifestJson, intent.ManifestHash,
            intent.PermissionsJson,
            intent.ChannelsJson, (long)cap, intent.CommandNamespace!, intent.ActorId, now,
            intent.ManageableRoleIdsJson);
        var profile = User.CreateBot(profileId, intent.DisplayName!, installationId);
        profile.RecordJoinedAt(now);
        database.Users.Add(profile);
        database.BotInstallations.Add(installation);
        database.BotCredentials.Add(new BotCredential(request.CredentialId, installationId, digest.Hash(request.Secret),
            now));
        intent.Complete(installationId, proof, now);
        SqliteAuditWriter.Append(database, actorId, "BotInstalled", profileId);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new BotInstallationExchangeResponse(intent.InstanceId, installationId, profileId, request.CredentialId,
            intent.ReceiptExpiresAt!.Value);
    }

    public async Task<BotTokenResponse> TokenAsync(BotTokenRequest request, CancellationToken ct)
    {
        RequireSecret(request.Secret);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var installation = await InstallationForMutationAsync(request.InstallationId, ct);
        installation.RequireActive();
        await RequireCredentialAsync(request.InstallationId, request.CredentialId, request.Secret, ct);
        authenticationBudget.Require(request.InstallationId);
        if (!BotApiVersions.IsValid(request.SupportedApiVersions))
            throw new BotRuleException("InvalidRequest", "Supported bot API versions are required.");
        var apiVersion = RequireApiVersion(Manifest(installation.ManifestJson, installation.ApplicationOrigin),
            request.SupportedApiVersions);
        var now = clock.GetUtcNow();
        var sessionId = request.SessionId ?? Guid.NewGuid();
        if (sessionId == Guid.Empty) throw InvalidCredentials();
        var bearer = $"bot_{sessionId:N}_{tokens.GenerateBase64Url(32)}";
        var session = await database.BotSessions.SingleOrDefaultAsync(x => x.Id == sessionId, ct);
        if (request.SessionId is not null)
        {
            if (session is null || session.InstallationId != installation.Id || session.RevokedAt is not null ||
                session.AuthorizationGeneration != installation.AuthorizationGeneration ||
                session.ExpiresAt <= now) throw InvalidCredentials();
            if (!request.SupportedApiVersions.Contains(session.ApiVersion) ||
                !BotApiVersions.Supported.Contains(session.ApiVersion) ||
                !Manifest(installation.ManifestJson, installation.ApplicationOrigin).SupportedApiVersions
                    .Contains(session.ApiVersion))
                throw new BotRuleException("BotApiVersionUnsupported",
                    "This session's bot API version is no longer supported.");
            session.Renew(digest.Hash(bearer), installation.AuthorizationGeneration, now);
        }
        else
        {
            if (await database.BotSessions.CountAsync(x => x.InstallationId == installation.Id && x.RevokedAt == null &&
                                                           x.ExpiresAt > now &&
                                                           x.AuthorizationGeneration ==
                                                           installation.AuthorizationGeneration, ct) >= 16)
                throw new Rokat.Application.Channels.TextChannelException("RateLimited",
                    "The installation session budget is exhausted.");
            session = new BotSession(sessionId, installation.Id, digest.Hash(bearer),
                installation.AuthorizationGeneration, now, apiVersion);
            database.BotSessions.Add(session);
        }

        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        var instanceId = await database.ServerSettings.AsNoTracking().Select(x => x.InstanceId).SingleAsync(ct);
        return new BotTokenResponse(bearer, session.Id, session.ExpiresAt, now, installation.AuthorizationGeneration,
            ServerVersion,
            instanceId, BotFeatures.SchemaVersion, session.ApiVersion, BotFeatures.All, new BotLimitsDto());
    }

    public async Task<BotCredentialRotationResponse> RotateAsync(BotCredentialRotationRequest request,
        CancellationToken ct)
    {
        RequireRequest(request.RequestId);
        RequireSecret(request.Secret);
        RequireSecret(request.NewSecret);
        if (request.NewCredentialId == Guid.Empty || request.NewCredentialId == request.CredentialId)
            throw InvalidCredentials();
        await using var tx = await database.BeginChannelMutationAsync(ct);
        var installation = await InstallationForMutationAsync(request.InstallationId, ct);
        installation.RequireActive();
        var credential =
            await database.BotCredentials.SingleOrDefaultAsync(
                x => x.Id == request.CredentialId && x.InstallationId == request.InstallationId, ct);
        // A previously revoked credential can only retrieve its exact rotation receipt, never authorize a new action.
        if (credential is null || !digest.VerifyPersistent(request.Secret, credential.SecretHash))
            throw InvalidCredentials();
        authenticationBudget.Require(request.InstallationId);
        var prior = await ReadReceiptAsync<BotCredentialRotationResponse>(installation.Id, request.RequestId, "Rotate",
            request, ct);
        if (prior.Found)
        {
            await tx.CommitAsync(ct);
            return prior.Value!;
        }

        if (credential.RevokedAt is not null) throw InvalidCredentials();
        if (await database.BotCredentials.AnyAsync(x => x.Id == request.NewCredentialId, ct)) throw Conflict();
        var now = clock.GetUtcNow();
        credential.Revoke(now);
        installation.InvalidateAuthorization();
        database.BotCredentials.Add(new BotCredential(request.NewCredentialId, installation.Id,
            digest.Hash(request.NewSecret), now));
        await RevokeSessionsAsync(installation.Id, ct);
        var response = new BotCredentialRotationResponse(request.NewCredentialId, installation.AuthorizationGeneration,
            now.AddHours(24));
        AddReceipt(installation.Id, request.RequestId, "Rotate", request, response);
        SqliteAuditWriter.Append(database, installation.BotProfileId, "BotCredentialsRotated",
            installation.BotProfileId);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return response;
    }

    public async Task<BotMeDto> GetSelfAsync(BotPrincipal principal, CancellationToken ct)
    {
        await access.RequireCurrentAsync(principal, ct);
        return await SelfDtoAsync(principal, ct);
    }

    public async Task<BotMeDto> EditOwnProfileAsync(BotPrincipal principal, BotOwnProfileUpdateRequest request,
        CancellationToken ct)
    {
        RequireRequest(request.RequestId);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireCurrentAsync(principal, ct);
        var prior = await ReadReceiptAsync<BotMeDto>(principal.InstallationId, request.RequestId, "OwnProfile", request,
            ct);
        if (prior.Found)
        {
            await tx.CommitAsync(ct);
            return prior.Value!;
        }

        var profile = await database.Users.SingleAsync(x => x.Id == principal.UserId, ct);
        if (profile.ProfileVersion != request.ExpectedProfileVersion) throw Conflict();
        profile.EditProfile(new ProfileEdit(null, false, null, false, null, request.AboutMe, request.CustomStatus, null,
            null, null, null));
        var value = await SelfDtoAsync(principal, ct);
        AddReceipt(principal.InstallationId, request.RequestId, "OwnProfile", request, value);
        SqliteAuditWriter.Append(database, principal.UserId, "BotOwnProfileChanged", principal.UserId);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return value;
    }

    public async Task ProposeManifestAsync(BotPrincipal principal, BotManifestProposalRequest request,
        CancellationToken ct)
    {
        RequireRequest(request.RequestId);
        await access.RequireCurrentAsync(principal, ct);
        if ((await ReadReceiptAsync<bool>(principal.InstallationId, request.RequestId, "Proposal", request, ct)).Found)
            return;
        var snapshot = await database.BotInstallations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == principal.InstallationId && x.State != BotInstallationState.Deleted, ct)
            ?? throw NotFound();
        var raw = Serialize(request.Manifest);
        if (Encoding.UTF8.GetByteCount(raw) > 65536)
            throw new BotRuleException("BotConfigurationInvalid", "The configuration exceeds 64 KiB.");
        var manifest = BotManifestValidation.Read(raw, snapshot.ApplicationOrigin);
        if (manifest.ApplicationId != snapshot.ApplicationId)
            throw new BotRuleException("BotConfigurationInvalid", "The application identity cannot change.");

        var expected = await VerifyInstallationAsync(snapshot, ct);

        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireCurrentAsync(principal, ct);
        var prior = await ReadReceiptAsync<bool>(principal.InstallationId, request.RequestId, "Proposal", request, ct);
        if (prior.Found)
        {
            await tx.CommitAsync(ct);
            return;
        }

        var installation = await InstallationAsync(principal.InstallationId, ct);
        installation.RequireVersion(snapshot.Version);
        if (snapshot.ApplicationOrigin != installation.ApplicationOrigin ||
            snapshot.ApplicationId != installation.ApplicationId ||
            expected != await RequireBotTrustAsync(installation.ApplicationOrigin, installation.ApplicationId, ct))
            throw BotRemoteHttp.IdentityConflict();
        await ReceiveManifestAsync(installation, manifest, raw, principal.UserId, ct);
        AddReceipt(principal.InstallationId, request.RequestId, "Proposal", request, true);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> DispatchNextHandshakeAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var candidate = await database.BotInstallationIntents.AsNoTracking()
            .Where(x => x.State == BotInstallationIntentState.Connecting && x.CodeChallenge == null &&
                        x.NextAttemptAt <= now)
            .OrderBy(x => x.NextAttemptAt).FirstOrDefaultAsync(ct);
        if (candidate is null) return false;
        if (candidate.ExpiresAt <= now)
        {
            await using var expiredTx = await database.BeginChannelMutationAsync(ct);
            var expired = await IntentAsync(candidate.Id, ct);
            expired.Expire(now);
            await database.SaveChannelChangesAsync(ct);
            await expiredTx.CommitAsync(ct);
            return true;
        }

        try
        {
            var manifest = Manifest(candidate.ManifestJson, candidate.ApplicationOrigin);
            var expected = await RequireBotTrustAsync(candidate.ApplicationOrigin, manifest.ApplicationId, ct);
            var response = await remote.RequestHandshakeAsync(manifest.InstallationEndpoint,
                new BotInstallationHandshakeRequest(candidate.Id, candidate.InstanceId, options.PublicServerOrigin,
                    ServerVersion, candidate.ManifestHash,
                    JsonSerializer.Deserialize<string[]>(candidate.PermissionsJson) ?? [],
                    JsonSerializer.Deserialize<Guid[]>(candidate.ChannelsJson) ?? [], candidate.ExpiresAt,
                    RequireApiVersion(manifest), Features: BotFeatures.All, Limits: new BotLimitsDto(),
                    ManageableRoleIds: JsonSerializer.Deserialize<Guid[]>(candidate.ManageableRoleIdsJson) ?? []), expected, ct);
            if (response.ApiVersion != RequireApiVersion(manifest))
                throw new BotRuleException("BotApiVersionUnsupported",
                    "The installation service did not accept the negotiated API version.");
            await using var tx = await database.BeginChannelMutationAsync(ct);
            await RequireAdministratorAsync(candidate.AdministrationSessionId, ct);
            var intent = await IntentAsync(candidate.Id, ct);
            if (intent.State != BotInstallationIntentState.Connecting || intent.ExpiresAt <= clock.GetUtcNow())
            {
                intent.Expire(clock.GetUtcNow());
                await database.SaveChannelChangesAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            }

            intent.BindChallenge(response.RemoteRequestId, response.CodeChallenge, clock.GetUtcNow());
            await database.SaveChannelChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is BotRuleException or ConnectionSecurityException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            database.ChangeTracker.Clear();
            await using var tx = await database.BeginChannelMutationAsync(ct);
            await database.ServerSettings.Where(x => x.Id == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, x => x.Name), ct);
            var intent = await IntentAsync(candidate.Id, ct);
            if (intent.State == BotInstallationIntentState.Connecting)
            {
                if (intent.ExpiresAt <= clock.GetUtcNow()) intent.Expire(clock.GetUtcNow());
                else if (ex is BotRuleException { Code: "BotApiVersionUnsupported" })
                    intent.Fail("BotApiVersionUnsupported");
                else if (ex is BotRuleException { Code: "ServerIdentityMismatch" })
                    intent.Fail("ServerIdentityMismatch");
                else intent.Retry(clock.GetUtcNow());
                await database.SaveChannelChangesAsync(ct);
            }

            await tx.CommitAsync(ct);
        }

        return true;
    }

    private async Task RequireCredentialAsync(Guid installationId, Guid credentialId, string secret,
        CancellationToken ct)
    {
        var credential = await database.BotCredentials.SingleOrDefaultAsync(
            x => x.Id == credentialId && x.InstallationId == installationId && x.RevokedAt == null, ct);
        if (credential is null || !digest.VerifyPersistent(secret, credential.SecretHash)) throw InvalidCredentials();
    }

    private async Task<BotMeDto> SelfDtoAsync(BotPrincipal principal, CancellationToken ct)
    {
        var installation = await InstallationAsync(principal.InstallationId, ct);
        var session = await database.BotSessions.AsNoTracking().SingleAsync(x => x.Id == principal.SessionId, ct);
        var profile = await database.Users.SingleAsync(x => x.Id == principal.UserId, ct);
        var instanceId = await database.ServerSettings.AsNoTracking().Select(x => x.InstanceId).SingleAsync(ct);
        return new BotMeDto(await InstallationDtoAsync(installation, ct), session.Id, session.ExpiresAt,
            clock.GetUtcNow(),
            ServerVersion, instanceId, BotFeatures.SchemaVersion, session.ApiVersion, BotFeatures.All,
            new BotLimitsDto(),
            profile.AboutMe, profile.CustomStatus);
    }

    private static void RequireSecret(string secret)
    {
        // SDK-generated base64url secrets carry at least 256 random bits; bounded input is never treated as a human password.
        if (secret is null || secret.Length is < 43 or > 128 ||
            secret.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_')) throw InvalidCredentials();
    }

    private static ConnectionSecurityException InvalidCredentials()
    {
        return new ConnectionSecurityException("The bot credentials or installation proof are invalid.",
            "BotCredentialsInvalid");
    }
}
