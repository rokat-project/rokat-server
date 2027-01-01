using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Bots;

/// <summary>Bounds resource recovery journals, receipts, abandoned subscriptions and temporary selected-file grants.</summary>
public sealed class BotResourceRetentionWorker(IServiceScopeFactory scopes, ILogger<BotResourceRetentionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
                await RetainAsync(db, DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "BotResourceRetention",
                    failureCode: "BotResourceRetentionDeferred");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal static async Task RetainAsync(RokatDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        // Keep the common timestamp as a parameter: SQLite cannot translate DateTimeOffset.UtcNow in SQL.
        var cutoff = now.AddHours(-24);
        var abandonedCutoff = now.AddMinutes(-5);
        await db.PurgeBotResourceEventsAsync(cutoff, ct);
        await db.BotResourceReceipts.Where(x => x.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
        await db.BotMediaOperations.Where(x => x.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
        var abandonedMedia = await db.BotMediaOperations
            .Where(x => x.State == "Pending" && x.CreatedAt < abandonedCutoff)
            .Take(128).ToArrayAsync(ct);
        foreach (var operation in abandonedMedia) operation.Fail("BotMediaOperationInterrupted");
        if (abandonedMedia.Length > 0) await db.SaveChangesAsync(ct);
        await db.BotResultAttachments.Where(x => db.BotInteractionResults.Any(result => result.Id == x.ResultId &&
                (result.Deleted || (!result.IsPublic && db.BotInteractions.Any(invocation =>
                    invocation.Id == result.InteractionId && invocation.ExpiresAt <= now)))))
            .ExecuteDeleteAsync(ct);
        await db.BotSelectedFileGrants.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(ct);
    }
}
