using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Media;

/// <summary>Integrates machine admissions with the existing room lifecycle and exact directional receive consent.</summary>
public sealed partial class RuntimeMediaSessionStore : IBotMediaAdmissionGuard
{
    public async Task ReconcileBotAdmissionsAsync(CancellationToken cancellationToken = default)
    {
        // Retired identities remain until SFU removal is confirmed, including across control-plane outages.
        var admissions = state.Admissions.Values.Where(x => x.BotInstallationId.HasValue &&
                                                            (!x.RevokedAt.HasValue || !x.RevocationConfirmed))
            .ToArray();
        foreach (var admission in admissions)
            if (admission is { RevokedAt: not null, RevocationConfirmed: false })
                botRevocations?.Schedule(admission.Id);

        foreach (var group in admissions.GroupBy(x => (x.ChannelId, x.RoomId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.Rooms.TryGetValue(group.Key.ChannelId, out var room) || room.Id != group.Key.RoomId) continue;
            // Bound room ownership to a small local-only batch. No SFU calls occur under this gate.
            foreach (var batch in group.Chunk(8))
            {
                if (!await room.Gate.WaitAsync(TimeSpan.FromMilliseconds(100), cancellationToken)) continue;
                try
                {
                    if (!state.Rooms.TryGetValue(group.Key.ChannelId, out var current) || current != room) break;
                    var active = batch.Where(x => !x.RevokedAt.HasValue).ToArray();
                    var rules = await _rulesReader.ReadBatchAsync(group.Key.ChannelId, active, cancellationToken);
                    foreach (var admission in batch)
                    {
                        if (!admission.RevokedAt.HasValue)
                        {
                            if (rules.TryGetValue(admission.Id, out var currentRules))
                            {
                                // Losing a source retires the identity before any slow SFU call.
                                if (!RevokeChangedBotConsent(admission, currentRules))
                                    await ApplyRulesAsync(admission, currentRules, cancellationToken, false);
                            }
                            else
                            {
                                state.Revoke(admission, clock.GetUtcNow(), "BotAuthorizationLost");
                                state.Changed(admission.ChannelId);
                            }
                        }

                        if (admission is { RevokedAt: not null, RevocationConfirmed: false })
                        {
                            room.Wake();
                            botRevocations?.Schedule(admission.Id);
                        }
                    }
                }
                catch (Exception exception) when (exception is MediaAccessException ||
                                                  (exception is OperationCanceledException &&
                                                   !cancellationToken.IsCancellationRequested))
                {
                    room.LastError = "ParticipantRemovalPending";
                }
                finally
                {
                    room.Gate.Release();
                }
            }
        }
    }

    public async Task ConfirmBotRevocationAsync(Guid admissionId, CancellationToken cancellationToken = default)
    {
        if (!state.Admissions.TryGetValue(admissionId, out var admission) || !admission.BotInstallationId.HasValue ||
            !admission.RevokedAt.HasValue || admission.RevocationConfirmed) return;
        if (!state.Rooms.TryGetValue(admission.ChannelId, out var room) || room.Id != admission.RoomId)
        {
            await NetworkAsync(ct => control.RemoveParticipantAsync(admission.RoomId, admission.Identity, ct),
                cancellationToken);
            admission.RevocationConfirmed = true;
            return;
        }

        await room.WaitAsync(cancellationToken);
        try
        {
            if (!admission.RevocationConfirmed)
            {
                await RemoveAsync(room, admission.Identity, cancellationToken);
                state.Changed(admission.ChannelId);
            }
        }
        finally
        {
            room.Gate.Release();
        }
    }

    public async Task<MediaSessionAccess> GetBotAccessAsync(Rokat.Application.Bots.BotPrincipal actor, Guid admissionId,
        CancellationToken cancellationToken = default)
    {
        var principal = actor.ToSessionPrincipal();
        var admission = Owned(principal, admissionId)!;
        if (admission.BotInstallationId != actor.InstallationId || admission.RevokedAt.HasValue)
            throw new MediaAccessException("AdmissionExpired");
        var room = ExistingRoom(admission);
        await room.WaitAsync(cancellationToken);
        try
        {
            if (admission.RevokedAt.HasValue) throw new MediaAccessException("AdmissionExpired");
            var rules = await _rulesReader.ReadAsync(principal, admission.ChannelId, cancellationToken);
            await ApplyRulesAsync(admission, rules, cancellationToken, false);
            return Access(admission, rules);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetBotReceiveSourcesAsync(Guid userId, Guid authSessionId,
        Guid admissionId, CancellationToken cancellationToken = default)
    {
        var admission = Owned(new SessionPrincipal(userId, authSessionId, 0), admissionId, true);
        if (admission is null || admission.RevokedAt.HasValue) return [];
        var rules = await _rulesReader.ReadAsync(admission.Principal, admission.ChannelId, cancellationToken);
        return MediaSourceNames.ToNames(rules.ReceiveSources);
    }

    public string GetBotRevocationState(Guid userId, Guid authSessionId, Guid admissionId)
    {
        var admission = Owned(new SessionPrincipal(userId, authSessionId, 0), admissionId, true);
        return admission is null ? state.Ready ? "Confirmed" : "Unavailable" :
            !admission.RevokedAt.HasValue ? "Active" :
            admission.RevocationConfirmed ? "Confirmed" : "RevocationPending";
    }

    private bool RevokeChangedBotConsent(RuntimeAdmission admission, MediaAdmissionRules rules)
    {
        if (!admission.BotInstallationId.HasValue || admission.RevokedAt.HasValue ||
            ((admission.Sources & ~rules.Sources) == 0 && admission.ReceiveSources == rules.ReceiveSources))
            return false;
        // Existing SFU subscriptions outlive a replacement JWT. Retire the identity before overwriting its consent.
        state.Revoke(admission, clock.GetUtcNow(), "BotMediaPermissionChanged");
        state.Changed(admission.ChannelId);
        botRevocations?.Schedule(admission.Id);
        return true;
    }
}
