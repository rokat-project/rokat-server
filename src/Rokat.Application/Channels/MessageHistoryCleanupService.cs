using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

public sealed record MessageCleanupBatch(
    int DeletedMessages,
    int DeletedAttachments,
    IReadOnlyList<Guid> FileIds,
    int ExpiredEvents = 0);

/// <summary>Deletes an authorized batch of old messages with durable events and unreferenced-file cleanup intent.</summary>
public interface IMessageHistoryCleanupStore
{
    Task<MessageCleanupBatch> PurgeBeforeAsync(AdministrationPrincipal actor, DateTimeOffset cutoff,
        DateTimeOffset now, int batchSize, CancellationToken ct);
}

/// <summary>Processes bounded one-off history cleanup against a fixed cutoff without changing automatic retention settings.</summary>
public sealed class MessageHistoryCleanupService(
    IMessageHistoryCleanupStore store,
    FileCatalogService files,
    TimeProvider clock)
{
    public async Task<MessageCleanupResponse> ClearAsync(AdministrationPrincipal actor, int olderThanDays,
        DateTimeOffset? requestedCutoff = null,
        CancellationToken ct = default)
    {
        if (olderThanDays is < 1 or > 36500)
            throw new ArgumentOutOfRangeException(nameof(olderThanDays),
                "The message age must be between 1 and 36500 days.");
        var now = clock.GetUtcNow();
        var latestCutoff = MessageRetentionPolicy.GetCutoff(olderThanDays, now)!.Value;
        var cutoff = requestedCutoff?.ToUniversalTime() ?? latestCutoff;
        if (cutoff > latestCutoff)
            throw new ArgumentException("The cutoff must not include messages newer than the requested age.");
        const int batchSize = 32;
        var batch = await store.PurgeBeforeAsync(actor, cutoff, now, batchSize, ct);
        foreach (var id in batch.FileIds) await files.DeleteUnreferencedAsync(id, ct);
        return new MessageCleanupResponse(batch.DeletedMessages, batch.DeletedAttachments, cutoff,
            batch.DeletedMessages == batchSize);
    }
}
