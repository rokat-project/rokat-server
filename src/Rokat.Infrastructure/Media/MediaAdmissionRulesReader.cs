using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Media;

/// <summary>Reads current authentication, channel permissions and publication limits for media admissions.</summary>
internal sealed class MediaAdmissionRulesReader(RokatDbContext database, TimeProvider clock)
{
    public async Task<MediaAdmissionRules> ReadAsync(SessionPrincipal principal, Guid channelId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await Moderation.MemberTimeoutAccess.RequireAsync(database, principal.UserId, clock, ct);
        if (principal.IsBot) return await ReadBotAsync(principal, channelId, now, ct);
        var settingsQuery = AdmissionSettingsQuery();
        var session = await (from authSession in database.AuthSessions.AsNoTracking()
                             where authSession.Id == principal.SessionId && authSession.UserId == principal.UserId
                             from serverSettings in settingsQuery
                             select new { Auth = authSession, Settings = serverSettings }).SingleOrDefaultAsync(ct);
        if (session is null ||
            !MediaAdmissionPolicy.IsSessionUsable(session.Auth, session.Settings.PasswordVersion, now))
            throw new SessionRevokedException();
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct) ??
                      throw new MediaAccessException("ChannelNotFound");
        var permissions =
            await new SqliteChannelAuthorizationStore(database).GetEffectiveAsync(principal.UserId, channelId, ct);
        var restrictions = await database.MediaRestrictions.AsNoTracking().Where(x => x.UserId == principal.UserId &&
            x.ChannelId == channelId &&
            x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now)).ToListAsync(ct);
        var decision = MediaAdmissionPolicy.EvaluateAuthorized(channel, permissions.Permissions, restrictions, now);
        return decision.Denial != MediaAdmissionDenial.None
            ? throw new MediaAccessException(decision.Denial.ToString())
            : new MediaAdmissionRules(session.Auth, channel, decision.Sources, session.Settings.Quality);
    }

    public async Task<IReadOnlyDictionary<Guid, MediaAdmissionRules>> ReadBatchAsync(Guid channelId,
        IReadOnlyList<RuntimeAdmission> admissions, CancellationToken ct)
    {
        var result = new Dictionary<Guid, MediaAdmissionRules>();
        if (admissions.Count == 0) return result;
        await ReadBotsAsync(channelId, admissions.Where(x => x.BotInstallationId.HasValue).ToArray(), result, ct);

        var humans = admissions.Where(x => !x.BotInstallationId.HasValue).ToArray();
        if (humans.Length == 0) return result;

        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct);
        if (channel is null || channel.IsArchived || channel.IsAfk || channel.Type != ChannelType.Voice) return result;
        var settings = await AdmissionSettingsQuery().SingleAsync(ct);
        var sessions = new Dictionary<Guid, AuthSession>();
        foreach (var batch in humans.Select(x => x.AuthSessionId).Distinct().Chunk(128))
            foreach (var session in await database.AuthSessions.AsNoTracking().Where(x => Enumerable.Contains(batch, x.Id))
                         .ToListAsync(ct))
                sessions[session.Id] = session;
        var userIds = humans.Select(x => x.UserId).Distinct().ToArray();
        var permissions =
            await new SqliteChannelAuthorizationStore(database).GetEffectiveBatchAsync(userIds, [channelId], ct);
        var restrictions = new List<MediaRestriction>();
        var timedOutUsers = new HashSet<Guid>();
        var observedAt = clock.GetUtcNow();
        foreach (var batch in userIds.Chunk(128))
        {
            var timedOut = await database.MemberTimeouts.AsNoTracking()
                .Where(x => x.ExpiresAt > observedAt && Enumerable.Contains(batch, x.UserId))
                .Select(x => x.UserId).ToListAsync(ct);
            if (timedOut.Count > 0) timedOutUsers.UnionWith(timedOut);
            restrictions.AddRange(await database.MediaRestrictions.AsNoTracking()
                .Where(x => x.ChannelId == channelId && Enumerable.Contains(batch, x.UserId) && x.RevokedAt == null &&
                            (x.ExpiresAt == null || x.ExpiresAt > observedAt)).ToListAsync(ct));
        }
        var restrictionsByUser = restrictions.ToLookup(x => x.UserId);
        foreach (var admission in humans)
        {
            if (timedOutUsers.Contains(admission.UserId)) continue;
            var now = clock.GetUtcNow();
            if (!sessions.TryGetValue(admission.AuthSessionId, out var session) || session.UserId != admission.UserId)
                continue;
            var effective = permissions.GetEffective(admission.UserId, channelId);
            var decision = MediaAdmissionPolicy.Evaluate(session, settings.PasswordVersion, channel,
                effective.Permissions, restrictionsByUser[admission.UserId], now);
            if (decision.Denial != MediaAdmissionDenial.None) continue;
            result[admission.Id] = new MediaAdmissionRules(session, channel, decision.Sources, settings.Quality);
        }

        return result;
    }

    private async Task ReadBotsAsync(Guid channelId, IReadOnlyList<RuntimeAdmission> admissions,
        Dictionary<Guid, MediaAdmissionRules> result, CancellationToken ct)
    {
        if (admissions.Count == 0) return;
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct);
        if (channel is null || channel.IsArchived || channel.IsAfk || channel.Type != ChannelType.Voice) return;

        var installations = new Dictionary<Guid, BotInstallation>();
        foreach (var batch in admissions.Select(x => x.BotInstallationId!.Value).Distinct().Chunk(128))
            foreach (var installation in await database.BotInstallations.AsNoTracking()
                         .Where(x => Enumerable.Contains(batch, x.Id)).ToListAsync(ct))
                installations[installation.Id] = installation;

        var sessions = new Dictionary<Guid, BotSession>();
        foreach (var batch in admissions.Select(x => x.AuthSessionId).Distinct().Chunk(128))
            foreach (var session in await database.BotSessions.AsNoTracking()
                         .Where(x => Enumerable.Contains(batch, x.Id)).ToListAsync(ct))
                sessions[session.Id] = session;

        var users = admissions.Select(x => x.UserId).Distinct().ToArray();
        var timedOut = new HashSet<Guid>();
        var observedAt = clock.GetUtcNow();
        foreach (var batch in users.Chunk(128))
        {
            // Match MemberTimeoutAccess, which exempts actual bot profiles from member timeouts.
            var ids = await database.MemberTimeouts.AsNoTracking()
                .Where(x => x.ExpiresAt > observedAt && Enumerable.Contains(batch, x.UserId) &&
                            !database.Users.Any(user => user.Id == x.UserId && user.BotInstallationId != null))
                .Select(x => x.UserId).ToListAsync(ct);
            timedOut.UnionWith(ids);
        }

        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetEffectiveBatchAsync(users, [channelId], ct);
        var settings = await AdmissionSettingsQuery().SingleAsync(ct);
        foreach (var admission in admissions)
        {
            var now = clock.GetUtcNow();
            if (timedOut.Contains(admission.UserId) ||
                !installations.TryGetValue(admission.BotInstallationId!.Value, out var installation) ||
                !sessions.TryGetValue(admission.AuthSessionId, out var session) ||
                !IsBotSessionUsable(admission.Principal, installation, session, now))
                continue;

            var scopes = (JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? [])
                .ToHashSet(StringComparer.Ordinal);
            // A voice channel cannot inherit a forum-post grant.
            var channels = JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? [];
            if (!scopes.Contains("voice.connect") || !channels.Contains(channelId)) continue;
            var effective = permissions.GetEffective(admission.UserId, channelId);
            var decision = MediaAdmissionPolicy.EvaluateAuthorized(channel, effective.Permissions, [], now);
            if (decision.Denial != MediaAdmissionDenial.None) continue;
            result[admission.Id] = new MediaAdmissionRules(null, channel, decision.Sources & Sources(scopes),
                settings.Quality, settings.PasswordVersion, MediaPublishSources.None, installation.Id);
        }
    }

    private async Task<MediaAdmissionRules> ReadBotAsync(SessionPrincipal principal, Guid channelId,
        DateTimeOffset now, CancellationToken ct)
    {
        var installation = await database.BotInstallations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == principal.BotInstallationId && x.BotProfileId == principal.UserId, ct);
        var session = await database.BotSessions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == principal.SessionId && x.InstallationId == principal.BotInstallationId,
                ct);
        if (installation is null || session is null || !IsBotSessionUsable(principal, installation, session, now))
            throw new MediaAccessException("AdmissionExpired");
        var scopes =
            (JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? [])
            .ToHashSet(StringComparer.Ordinal);
        if (!scopes.Contains("voice.connect") || !await Bots.BotResourceAccess.ChannelAllowedAsync(
                database, installation, channelId, ct))
            throw new MediaAccessException("Forbidden");
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct);
        var effective =
            await new SqliteChannelAuthorizationStore(database).GetEffectiveAsync(principal.UserId, channelId, ct);
        var decision = MediaAdmissionPolicy.EvaluateAuthorized(channel, effective.Permissions, [], now);
        if (decision.Denial != MediaAdmissionDenial.None) throw new MediaAccessException(decision.Denial.ToString());
        var settings = await AdmissionSettingsQuery().SingleAsync(ct);
        var send = Sources(scopes);
        const MediaPublishSources receive = MediaPublishSources.None;
        return new MediaAdmissionRules(null, channel!, decision.Sources & send, settings.Quality, settings.PasswordVersion,
            receive, installation.Id);
    }

    private static bool IsBotSessionUsable(SessionPrincipal principal, BotInstallation installation,
        BotSession session, DateTimeOffset now) =>
        installation.Id == principal.BotInstallationId && installation.BotProfileId == principal.UserId &&
        installation.State == BotInstallationState.Active && session.Id == principal.SessionId &&
        session.InstallationId == installation.Id && BotApiVersions.Supported.Contains(session.ApiVersion) &&
        !session.RevokedAt.HasValue && session.ExpiresAt > now && session.ApplicationLeaseExpiresAt > now &&
        session.AuthorizationGeneration == installation.AuthorizationGeneration &&
        principal.AuthorizationGeneration == installation.AuthorizationGeneration;

    private IQueryable<AdmissionSettings> AdmissionSettingsQuery() =>
        database.ServerSettings.AsNoTracking().Select(settings => new AdmissionSettings(settings.PasswordVersion,
            new ServerMediaQualityDto((ScreenSharePreset)settings.MaximumScreenSharePreset,
                settings.MaximumMicrophoneBitrateKbps, settings.MediaQualityVersion)));

    private sealed record AdmissionSettings(long PasswordVersion, ServerMediaQualityDto Quality);

    private static MediaPublishSources Sources(HashSet<string> permissions)
    {
        return permissions.Contains("voice.audio.send")
            ? MediaPublishSources.Microphone
            : MediaPublishSources.None;
    }
}

internal sealed record MediaAdmissionRules(
    AuthSession? Auth,
    Channel Channel,
    MediaPublishSources Sources,
    ServerMediaQualityDto Quality,
    long MachinePasswordVersion = 0,
    MediaPublishSources ReceiveSources = MediaPublishSources.Microphone | MediaPublishSources.Camera |
                                         MediaPublishSources.Screen | MediaPublishSources.ScreenAudio,
    Guid? BotInstallationId = null)
{
    public long PasswordVersion => Auth?.PasswordVersion ?? MachinePasswordVersion;
}
