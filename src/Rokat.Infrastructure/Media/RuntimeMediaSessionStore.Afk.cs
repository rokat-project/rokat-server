using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Media;

/// <summary>Maintains opt-in silent placements using client decisions and exact current media admissions.</summary>
public sealed partial class RuntimeMediaSessionStore
{
    public Task<AfkSettingsDto> ReadSettingsAsync(CancellationToken ct = default)
    {
        return database.ServerSettings
            .AsNoTracking()
            .Select(x => new AfkSettingsDto(x.AfkChannelId, x.AfkName, x.AfkTimeoutMinutes, x.AfkVersion))
            .SingleAsync(ct);
    }

    public async Task<AfkSettingsDto> UpdateSettingsAsync(Guid adminSessionId, UpdateAfkSettingsRequest request,
        CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty || request.ExpectedVersion < 1 || request.TimeoutMinutes <= 0 ||
            string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 128)
            throw new ArgumentException("Invalid AFK settings.");
        await state.AfkGate.WaitAsync(ct);
        try
        {
            await using var transaction = await database.BeginChannelMutationAsync(ct);
            await database.Database.ExecuteSqlRawAsync(
                "UPDATE `ServerSettings` SET `AfkVersion` = `AfkVersion` WHERE `Id` = 1", ct);
            var actorId = await Security.AdministrationStoreAccess.RequireAsync(database,
                adminSessionId,
                ChannelPermission.ManageMediaSettings, clock, ct);
            var settings = await database.ServerSettings.SingleAsync(ct);
            await database.Entry(settings).ReloadAsync(ct);
            if (settings.AfkVersion != request.ExpectedVersion)
                throw new TextChannelException("Conflict", "AFK settings changed since they were loaded.");
            var channel = settings.AfkChannelId is { } id
                ? await database.Channels.SingleAsync(x => x.Id == id, ct)
                : null;
            if (request.Enabled)
            {
                if (channel is null)
                {
                    var position = (await database.Channels.MaxAsync(x => (int?)x.Position, ct) ?? -1) + 1;
                    channel = new Channel(Guid.NewGuid(), ChannelType.Voice, request.Name.Trim(), position);
                    channel.MarkAsAfk();
                    database.Channels.Add(channel);
                }
                else
                {
                    channel.Rename(request.Name.Trim());
                }
            }
            else
            {
                channel?.Archive(clock.GetUtcNow());
            }

            if (channel is not null)
                SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
            settings.SetAfk(request.Enabled ? channel!.Id : null, request.Name.Trim(), request.TimeoutMinutes);
            SqliteAuditWriter.Append(database, actorId, "AfkSettingsChanged", settings.InstanceId);
            await database.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            foreach (var entry in state.AfkPlacements.ToArray())
                if (!request.Enabled) RemoveAfk(entry.Key);
                else
                    state.AfkPlacements.TryUpdate(entry.Key, entry.Value with { Name = settings.AfkName }, entry.Value);

            return new AfkSettingsDto(settings.AfkChannelId, settings.AfkName, settings.AfkTimeoutMinutes,
                settings.AfkVersion);
        }
        finally
        {
            state.AfkGate.Release();
        }
    }

    public Task<AfkStateResponse> GetStateAsync(SessionPrincipal principal, CancellationToken ct = default) =>
        GetStateAtAsync(principal, clock.GetUtcNow(), ct);

    private async Task<AfkStateResponse> GetStateAtAsync(SessionPrincipal principal, DateTimeOffset observedAt,
        CancellationToken ct)
    {
        await RequireAfkSessionAsync(principal, ct);
        var settings = await ReadSettingsAsync(ct);
        if (state.AfkPlacements.TryGetValue(principal.UserId, out var moved) &&
            moved.AuthSessionId == principal.SessionId && moved.MovedToChannelId is not null)
            return new AfkStateResponse(settings, null, moved.MovedToChannelId, moved.MovedToChannelName);
        if (state.Recovery.PendingAfkMove(principal) is { } pending)
            return new AfkStateResponse(settings, null, pending.ChannelId, pending.Name);
        var placement = state.AfkPlacements.TryGetValue(principal.UserId, out var current) &&
                        current.AuthSessionId == principal.SessionId && current.ChannelId == settings.ChannelId
            ? current.ToDto() with { Name = settings.Name }
            : null;
        if (placement is not null)
            state.AfkPlacements.TryUpdate(principal.UserId,
                current! with { Name = settings.Name, LastSeenAt = observedAt }, current);
        return new AfkStateResponse(settings, placement);
    }

    public async Task<AfkStateResponse> ReportAsync(SessionPrincipal principal, ReportActivityRequest request,
        CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty || request.SettingsVersion < 1 || request.VoiceSessionId == Guid.Empty)
            throw new ArgumentException("Invalid activity report.");
        // The report describes input at its observation time. Waiting for the AFK queue and profile
        // must not advance placement, revocation or presence timestamps into the future.
        var observedAt = clock.GetUtcNow();
        await state.AfkGate.WaitAsync(ct);
        try
        {
            var loginExpiresAt = await RequireAfkSessionAsync(principal, ct);
            var settings = await ReadSettingsAsync(ct);
            using var profile = await state.AcquireProfileAsync(principal.UserId, ct);
            if (state.AfkPlacements.TryGetValue(principal.UserId, out var previous) &&
                AfkActivityReportPolicy.ShouldClearPlacement(request.VoiceSessionId, settings.Version,
                    request.SettingsVersion, previous.AuthSessionId, principal.SessionId)) RemoveAfk(principal.UserId);
            // No server idle timer: only a fresh client decision for this exact admission can move it.
            var admission = request.VoiceSessionId is { } admissionId
                ? state.Admissions.GetValueOrDefault(admissionId)
                : null;
            if (AfkActivityReportPolicy.ShouldMove(request.IsActive, settings.ChannelId, settings.Version,
                    request.SettingsVersion, request.VoiceSessionId, admission?.Model, principal.UserId,
                    principal.SessionId))
                await MoveToAfkCoreAsync(principal, settings, admission!, observedAt, loginExpiresAt, ct);
            return await GetStateAtAsync(principal, observedAt, ct);
        }
        finally
        {
            state.AfkGate.Release();
        }
    }

    public async Task<AfkStateResponse> EnterAfkAsync(SessionPrincipal principal, Guid channelId,
        Guid? expectedExistingSessionId, CancellationToken ct = default)
    {
        var observedAt = clock.GetUtcNow();
        await state.AfkGate.WaitAsync(ct);
        try
        {
            var loginExpiresAt = await RequireAfkSessionAsync(principal, ct);
            await Moderation.MemberTimeoutAccess.RequireAsync(database, principal.UserId, clock,
                ct);
            var settings = await ReadSettingsAsync(ct);
            if (settings.ChannelId != channelId) throw new MediaAccessException("ChannelNotFound");
            var permissions =
                await new SqliteChannelAuthorizationStore(database).GetEffectiveAsync(principal.UserId, channelId, ct);
            if (!permissions.Has(ChannelPermission.ViewChannel | ChannelPermission.Connect))
                throw new MediaAccessException("Forbidden");
            using var profile = await state.AcquireProfileAsync(principal.UserId, ct);
            var admission =
                state.Admissions.Values.SingleOrDefault(x => x.UserId == principal.UserId && x.RevokedAt is null);
            if (admission?.Id != expectedExistingSessionId)
                throw new MediaAccessException("MediaSessionConflict");
            await MoveToAfkCoreAsync(principal, settings, admission, observedAt, loginExpiresAt, ct);
            return await GetStateAtAsync(principal, observedAt, ct);
        }
        finally
        {
            state.AfkGate.Release();
        }
    }

    private async Task MoveToAfkCoreAsync(SessionPrincipal principal, AfkSettingsDto settings,
        RuntimeAdmission? admission, DateTimeOffset observedAt, DateTimeOffset loginExpiresAt, CancellationToken ct)
    {
        await Moderation.MemberTimeoutAccess.RequireAsync(database, principal.UserId, clock, ct);
        if (admission is not null)
        {
            var room = ExistingRoom(admission);
            await room.WaitAsync(ct);
            try
            {
                if (admission.RevokedAt is not null) return;
                state.Revoke(admission, observedAt, "Afk");
                Place(admission.Id);
                state.Changed(admission.ChannelId);
                await RemoveAsync(room, admission.Identity, ct);
            }
            finally
            {
                room.Gate.Release();
            }
        }
        else Place(Guid.NewGuid());

        void Place(Guid sessionId)
        {
            var placement = new RuntimeAfkPlacement(principal.UserId, principal.SessionId, settings.ChannelId!.Value,
                settings.Name, sessionId, observedAt);
            state.Recovery.PlaceAfk(placement, loginExpiresAt);
            state.AfkPlacements[principal.UserId] = placement;
            state.Changed(placement.ChannelId);
        }
    }

    private async Task<DateTimeOffset> RequireAfkSessionAsync(SessionPrincipal principal, CancellationToken ct)
    {
        var session = await database.AuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == principal.SessionId && x.UserId == principal.UserId, ct);
        if (session is null || !session.IsUsable(clock.GetUtcNow())) throw new SessionRevokedException();
        var passwordVersion =
            await database.ServerSettings.AsNoTracking().Select(x => x.PasswordVersion).SingleAsync(ct);
        if (session.PasswordVersion != passwordVersion) throw new SessionRevokedException();
        return session.AccessExpiresAt;
    }

    private void RemoveAfk(Guid userId)
    {
        if (state.AfkPlacements.TryRemove(userId, out var placement)) state.Changed(placement.ChannelId);
    }
}
