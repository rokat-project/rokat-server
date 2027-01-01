using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Files;

/// <summary>Sweeps store-owned abandoned temporary files at startup and on a configurable schedule.</summary>
public sealed class ServerTemporaryFileCleanupWorker(
    IServiceScopeFactory scopeFactory,
    FileStorageOptions options,
    TimeProvider timeProvider,
    ILogger<ServerTemporaryFileCleanupWorker> logger,
    StorageCleanupDiagnostics diagnostics) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer =
            new PeriodicTimer(TimeSpan.FromMinutes(options.TemporaryCleanupIntervalMinutes), timeProvider);
        do
        {
            try
            {
                diagnostics.Started("temp");
                await using var scope = scopeFactory.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
                var days = await database.ServerSettings.AsNoTracking().Where(x => x.Id == 1)
                    .Select(x => (int?)x.ServiceRetentionDays).SingleOrDefaultAsync(stoppingToken) ?? 1;
                var cutoff = DataRetentionPolicy.Cutoff(timeProvider.GetUtcNow(), days);
                var removed = 0;
                if (scope.ServiceProvider.GetRequiredService<IFileBlobStore>() is LocalFileBlobStore blobs)
                    removed += blobs.CleanupTemporaryFiles(cutoff);
                if (scope.ServiceProvider.GetRequiredService<IFilePreviewStore>() is LocalFilePreviewStore previews)
                    removed += previews.CleanupTemporaryFiles(cutoff);
                removed += scope.ServiceProvider.GetRequiredService<AvatarFileStorage>().CleanupTemporaryFiles(cutoff);
                removed += scope.ServiceProvider.GetRequiredService<SetupPasswordFileStore>()
                    .CleanupTemporaryFiles(cutoff);
                removed += scope.ServiceProvider.GetRequiredService<HttpRequestTemporaryFiles>().Cleanup(cutoff);
                diagnostics.Succeeded("temp", removed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                diagnostics.Failed("temp", exception.GetType().Name);
                SafeWorkerFailure.Write(logger, exception, "ServerTemporaryFileCleanup");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
