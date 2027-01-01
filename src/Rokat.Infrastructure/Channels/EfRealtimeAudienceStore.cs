using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Reads current subscription admission with indexed sessions and profile bans without tracked state.</summary>
public sealed class EfRealtimeAudienceStore(RokatDbContext database) : IRealtimeAudienceStore
{
    private const int BatchSize = 128;

    public async Task<IReadOnlyList<RealtimeAudienceSessionState>> GetUsableSessionsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var result = new List<RealtimeAudienceSessionState>();
        foreach (var batch in sessionIds.Where(x => x != Guid.Empty).Distinct().Chunk(BatchSize))
        {
            var rows = await (
                    from session in database.AuthSessions.AsNoTracking()
                    where Enumerable.Contains(batch, session.Id) && session.RevokedAt == null
                                                                 && session.AccessExpiresAt > now
                    join user in database.Users.AsNoTracking() on session.UserId equals user.Id
                    from settings in database.ServerSettings.AsNoTracking()
                    where settings.Id == 1 && settings.PasswordVersion == session.PasswordVersion
                                           && !database.BanFingerprints.AsNoTracking().Any(fingerprint =>
                                               fingerprint.UserId == session.UserId &&
                                               fingerprint.Kind == BanFingerprintKind.Profile
                                               && database.BanRules.AsNoTracking().Any(rule =>
                                                   rule.Id == fingerprint.BanRuleId
                                                   && rule.RevokedAt == null &&
                                                   (rule.ExpiresAt == null || rule.ExpiresAt > now)))
                    select new RealtimeAudienceSessionState(session.Id, session.UserId, session.AccessTokenHash,
                        user.DisplayName))
                .ToListAsync(cancellationToken);
            result.AddRange(rows);
        }

        return result;
    }
}
