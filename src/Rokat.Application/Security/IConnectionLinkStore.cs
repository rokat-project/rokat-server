using Rokat.Domain.Security;

namespace Rokat.Application.Security;

/// <summary>Stores tracked references and unique profile admissions in the shared security transaction.</summary>
public interface IConnectionLinkStore
{
    Task<TrackedConnectionLink?> FindAsync(Guid id, CancellationToken cancellationToken);
    Task<TrackedConnectionLink?> FindByCodeAsync(string code, CancellationToken cancellationToken);
    Task AddAsync(TrackedConnectionLink link, CancellationToken cancellationToken);
    Task<long> CountUsesAsync(Guid linkId, CancellationToken cancellationToken);
    Task RecordUseAsync(Guid linkId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
    Task<ConnectionLinkStatisticsPage> ReadAsync(int page, CancellationToken cancellationToken);
}

public sealed record ConnectionLinkStatistics(TrackedConnectionLink Link, long Connections);

public sealed record ConnectionLinkStatisticsPage(IReadOnlyList<ConnectionLinkStatistics> Items, int TotalCount);
