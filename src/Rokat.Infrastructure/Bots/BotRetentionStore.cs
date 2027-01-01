using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Bots;

/// <summary>Bounds machine authentication and consent history while retaining permanent bot author identities.</summary>
public sealed class BotRetentionStore(RokatDbContext database, TimeProvider clock)
{
    public async Task PurgeAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now.AddHours(-24);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        var receipts = await database.BotCommandReceipts.AsNoTracking().Where(x => x.ExpiresAt <= now)
            .OrderBy(x => x.ExpiresAt).Select(x => new { x.ActorId, x.RequestId }).Take(128).ToArrayAsync(ct);
        foreach (var receipt in receipts)
            await database.BotCommandReceipts.Where(x =>
                    x.ActorId == receipt.ActorId && x.RequestId == receipt.RequestId && x.ExpiresAt <= now)
                .ExecuteDeleteAsync(ct);
        var intents = await database.BotInstallationIntents.Where(x => x.ExpiresAt < cutoff &&
                                                                       (x.ReceiptExpiresAt == null ||
                                                                        x.ReceiptExpiresAt <= now))
            .OrderBy(x => x.ExpiresAt).Select(x => x.Id).Take(128).ToArrayAsync(ct);
        await database.BotInstallationIntents.Where(x => intents.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var sessions = await database.BotSessions.Where(x => x.ExpiresAt < cutoff || x.RevokedAt < cutoff)
            .OrderBy(x => x.ExpiresAt).Select(x => x.Id).Take(128).ToArrayAsync(ct);
        await database.BotSessions.Where(x => sessions.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var credentials = await database.BotCredentials.Where(x => x.RevokedAt < cutoff)
            .OrderBy(x => x.RevokedAt).Select(x => x.Id).Take(128).ToArrayAsync(ct);
        await database.BotCredentials.Where(x => credentials.Contains(x.Id)).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
