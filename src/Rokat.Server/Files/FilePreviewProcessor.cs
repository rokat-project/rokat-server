using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Files;

/// <summary>Admits bounded preview work and gives new files and due recoverable retries a fair queue share.</summary>
public sealed class FilePreviewProcessor(
    RokatDbContext database,
    IFilePreviewGenerator generator,
    IFileBlobStore blobs,
    IFilePreviewStore previews,
    TimeProvider? timeProvider = null,
    ILogger<FilePreviewProcessor>? logger = null)
{
    private const int BatchSize = 8;
    private const int PreviewVersion = GeneratedFilePreview.Version;
    private static readonly TimeSpan BudgetRetryDelay = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<int> ProcessBatchAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var ready = database.FileObjects.Where(x => x.State == FileObjectState.Ready);
        var pending = await ready.Where(x => x.PreviewState == FilePreviewState.Pending)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.FileId).Take(BatchSize).ToListAsync(cancellationToken);
        var retries = await ready.Where(x => (x.PreviewState == FilePreviewState.RetryScheduled ||
                                              x.PreviewState == FilePreviewState.WaitingForBudget) &&
                                             x.PreviewNextAttemptAt <= now)
            .OrderBy(x => x.PreviewNextAttemptAt).ThenBy(x => x.CreatedAt).ThenBy(x => x.FileId)
            .Take(BatchSize).ToListAsync(cancellationToken);
        // Neither a continuous upload stream nor a retry backlog may occupy the entire batch.
        var newCount = Math.Min(pending.Count, Math.Max(BatchSize / 2, BatchSize - retries.Count));
        var batch = pending.Take(newCount).Concat(retries.Take(BatchSize - newCount)).ToArray();
        foreach (var file in batch) await ProcessOneAsync(file, cancellationToken);
        return batch.Length;
    }

    private async Task ProcessOneAsync(FileObject file, CancellationToken cancellationToken)
    {
        var operationId = Guid.NewGuid();
        string? key = null;
        var recorded = false;
        var attempted = false;
        FileMediaInfo? media = null;
        try
        {
            await using var source = await blobs.OpenReadAsync(file.StorageKey, cancellationToken);
            media = await generator.InspectAsync(source, cancellationToken);
            if (media is null)
            {
                file.MarkPreviewUnavailable(PreviewVersion);
                await SaveAsync(cancellationToken);
                return;
            }

            var available = Math.Max(0, previews.BudgetBytes - previews.UsedBytes - previews.ReservedBytes);
            var upperBound = (int)Math.Min(media.OutputBudget, available);
            if (!media.IsAnimated || media.RequiresOptimization)
            {
                if (file.PreviewVersion == PreviewVersion && upperBound < file.PreviewRequiredBudgetBytes)
                    throw new FileStorageQuotaExceededException(file.PreviewRequiredBudgetBytes, upperBound);
                if (upperBound == 0) throw new FileStorageQuotaExceededException(1, 0);
                await previews.ReserveAsync(operationId, upperBound, cancellationToken);
            }

            file.BeginPreviewAttempt();
            attempted = true;
            var generated = await generator.GenerateAsync(source, media, upperBound, cancellationToken);
            if (generated is null)
            {
                file.MarkPreviewUnavailable(PreviewVersion);
                await SaveAsync(cancellationToken);
                return;
            }

            if (!generated.UsesOriginal && (generated.Content.Length <= 0 || generated.Content.Length > upperBound))
                throw new InvalidOperationException("The preview generator exceeded its reserved output bound.");
            using var previewLease = await FilePreviewGate.EnterAsync(cancellationToken);
            if (!generated.UsesOriginal)
            {
                await using var content = new MemoryStream(generated.Content, false);
                key = await previews.StoreAsync(file.FileId, operationId, content, generated.Content.LongLength,
                    cancellationToken);
            }

            string? previousKey;
            using (await FileReferenceGate.EnterAsync(cancellationToken))
            {
                var attempts = file.PreviewAttempts;
                await database.Entry(file).ReloadAsync(cancellationToken);
                if (database.Entry(file).State == EntityState.Detached || file.State != FileObjectState.Ready) return;
                if (file.PreviewAttempts < attempts) file.BeginPreviewAttempt();
                previousKey = file.PreviewStorageKey;
                file.RecordPreview(PreviewVersion, key,
                    generated.UsesOriginal ? file.Size : generated.Content.LongLength,
                    generated.Width, generated.Height, generated.ContentType, generated.IsAnimated,
                    generated.UsesOriginal);
                await SaveAsync(cancellationToken);
                recorded = true;
            }

            if (previousKey is not null && previousKey != key)
                await previews.DeleteAsync(previousKey, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FilePreviewInfrastructureException)
        {
            file.DeferPreview(FilePreviewState.RetryScheduled, _clock.GetUtcNow() + TimeSpan.FromMinutes(1),
                PreviewVersion);
            await SaveAsync(cancellationToken);
            throw;
        }
        catch (FilePreviewDecodeException exception)
        {
            var level = exception.ResourceLimit ? LogLevel.Warning : LogLevel.Debug;
            if (logger?.IsEnabled(level) == true)
                logger.Log(level, "Preview generation stopped for {FileId}: {Reason}", file.FileId, exception.Message);
            file.MarkPreviewFailed(PreviewVersion);
            await SaveAsync(cancellationToken);
        }
        catch (FilePreviewBudgetException exception)
        {
            if (media is not null && exception.RequiredBytes > media.OutputBudget)
                file.MarkPreviewFailed(PreviewVersion);
            else
                file.DeferPreview(FilePreviewState.WaitingForBudget, _clock.GetUtcNow() + BudgetRetryDelay,
                    PreviewVersion, exception.RequiredBytes);
            await SaveAsync(cancellationToken);
        }
        catch (FileStorageQuotaExceededException exception)
        {
            file.DeferPreview(FilePreviewState.WaitingForBudget, _clock.GetUtcNow() + BudgetRetryDelay, PreviewVersion,
                checked((int)exception.RequestedBytes));
            await SaveAsync(cancellationToken);
        }
        catch (Exception exception) when (!recorded)
        {
            logger?.LogWarning(exception, "Preview generation will be retried for {FileId}", file.FileId);
            // Opening or inspecting the source can fail before generation starts. Count those
            // failures too so a missing original does not retry every five seconds indefinitely.
            if (!attempted) file.BeginPreviewAttempt();
            var seconds = Math.Min(600, 5 * Math.Pow(2, Math.Clamp(file.PreviewAttempts - 1, 0, 7)));
            file.DeferPreview(FilePreviewState.RetryScheduled, _clock.GetUtcNow().AddSeconds(seconds), PreviewVersion);
            await SaveAsync(cancellationToken);
        }
        finally
        {
            // Cancellation must not strand an in-memory reservation until the process restarts.
            await previews.ReleaseReservationAsync(operationId, CancellationToken.None);
            if (key is not null && !recorded) await previews.DeleteAsync(key, CancellationToken.None);
        }
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
    }
}
