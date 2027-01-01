using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Bots;

/// <summary>Composes the database predicate for a bot installation with a current online session.</summary>
public static class BotPresenceQueries
{
    public static IQueryable<Guid> ActiveInstallationIds(RokatDbContext database, DateTimeOffset now)
    {
        return ActiveInstallations(database, now).Select(installation => installation.Id);
    }

    public static IQueryable<Guid> ActiveProfileIds(RokatDbContext database, DateTimeOffset now)
    {
        return ActiveInstallations(database, now).Select(installation => installation.BotProfileId).Distinct();
    }

    private static IQueryable<BotInstallation> ActiveInstallations(RokatDbContext database, DateTimeOffset now)
    {
        return database.BotInstallations.AsNoTracking()
            .Where(installation => installation.State == BotInstallationState.Active &&
                                   database.BotSessions.Any(session => session.InstallationId == installation.Id &&
                                                                       session.RevokedAt == null &&
                                                                       session.ExpiresAt > now &&
                                                                       session.ApplicationLeaseExpiresAt > now &&
                                                                       session.AuthorizationGeneration ==
                                                                       installation.AuthorizationGeneration));
    }
}
