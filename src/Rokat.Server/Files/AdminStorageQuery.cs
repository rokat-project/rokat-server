using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Files;

/// <summary>Aggregates storage in SQL and materializes only one administrator page with exact ordinal name ordering.</summary>
public sealed class AdminStorageQuery(RokatDbContext database)
{
    public const int PageSize = 8;

    private static readonly string SqliteTotalsSql = CreateTotalsSql("INTEGER");
    private static readonly string MariaDbTotalsSql = CreateTotalsSql("SIGNED");
    private static readonly string SqliteRowsSql = CreateRowsSql(true);
    private static readonly string MariaDbRowsSql = CreateRowsSql(false);

    public static IReadOnlyList<string> Categories => FileStorageInventory.Categories;

    public async Task<AdminStorageSnapshot> ReadAsync(string category, int requestedPage,
        CancellationToken cancellationToken = default)
    {
        if (!Categories.Contains(category, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(category));
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var sqlite = database.Database.IsSqlite();
        if (sqlite)
            // UTF-8 BINARY order differs from .NET UTF-16 ordinal order for supplementary characters.
            ((SqliteConnection)database.Database.GetDbConnection()).CreateCollation("ROKAT_ORDINAL",
                static (left, right) => StringComparer.Ordinal.Compare(left, right));

        var totals = await database.Database.SqlQueryRaw<CategoryTotal>(sqlite ? SqliteTotalsSql : MariaDbTotalsSql)
            .ToListAsync(cancellationToken);
        var byCategory = totals.ToDictionary(total => total.Category, StringComparer.Ordinal);
        var summaries = Categories.Select(id => byCategory.TryGetValue(id, out var total)
            ? new AdminStorageCategoryDto(id, total.Count, total.Bytes)
            : new AdminStorageCategoryDto(id, 0, 0)).ToArray();
        var count = byCategory.GetValueOrDefault(category)?.Count ?? 0;
        var currentPage = (int)Math.Clamp(requestedPage, 0, Math.Max(0, (count - 1) / PageSize));
        await using var parameterFactory = database.Database.GetDbConnection().CreateCommand();
        var categoryParameter = parameterFactory.CreateParameter();
        categoryParameter.ParameterName = "@category";
        categoryParameter.Value = category;
        var offsetParameter = parameterFactory.CreateParameter();
        offsetParameter.ParameterName = "@offset";
        offsetParameter.Value = (long)currentPage * PageSize;
        var rows = await database.Database.SqlQueryRaw<StorageRow>(sqlite ? SqliteRowsSql : MariaDbRowsSql,
                categoryParameter, offsetParameter)
            .ToListAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new AdminStorageSnapshot(new AdminStoragePageDto(summaries, (AdminStorageFileDto[])[.. rows.Select(row =>
                        new AdminStorageFileDto(row.Id,
                            row.Name, row.Category, row.Size, row.OwnerName, row.ChannelName,
                            row.CreatedAt.HasValue
                                ? DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt.Value)
                                : null))],
                count, currentPage, PageSize),
            (string[])[.. rows.Select(row => row.ProfileKey).OfType<string>().Distinct(StringComparer.Ordinal)]);
    }

    // These templates combine fixed SQL fragments. The runtime category and offset are database parameters.
    private static string CreateTotalsSql(string countType)
    {
        return $"""
                SELECT i.`Category`, COUNT(*) AS `Count`,
                       CAST(SUM(i.`Size`) AS {countType}) AS `Bytes`
                FROM ({FileStorageInventory.Sql}) AS i
                GROUP BY i.`Category`
                """;
    }

    private static string CreateRowsSql(bool sqlite)
    {
        // MariaDB's binary string cast compares UTF-16BE bytes, including trailing spaces, like StringComparer.Ordinal.
        var innerOrder = sqlite ? "i.`Name` COLLATE ROKAT_ORDINAL" : "CAST(CONVERT(i.`Name` USING utf16) AS BINARY)";
        var outerOrder = sqlite ? "p.`Name` COLLATE ROKAT_ORDINAL" : "CAST(CONVERT(p.`Name` USING utf16) AS BINARY)";
        return $"""
                SELECT p.`Id`, p.`Name`, p.`Category`, p.`Size`, owner.`DisplayName` AS `OwnerName`,
                       p.`ChannelName`, p.`CreatedAt`, p.`ProfileKey`
                FROM (
                    SELECT i.* FROM ({FileStorageInventory.Sql}) AS i
                    WHERE i.`Category` = @category
                    ORDER BY i.`Size` DESC, {innerOrder}, i.`Id`, i.`AssetOrder`
                    LIMIT {PageSize} OFFSET @offset
                ) AS p
                LEFT JOIN `Users` AS owner ON owner.`Id` = p.`OwnerId`
                ORDER BY p.`Size` DESC, {outerOrder}, p.`Id`, p.`AssetOrder`
                """;
    }

    private sealed class CategoryTotal
    {
        public string Category { get; set; } = string.Empty;
        public long Count { get; set; }
        public long Bytes { get; set; }
    }

    private sealed class StorageRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public long Size { get; set; }
        public string? OwnerName { get; set; }
        public string? ChannelName { get; set; }
        public long? CreatedAt { get; set; }
        public string? ProfileKey { get; set; }
    }
}

public sealed record AdminStorageSnapshot(AdminStoragePageDto Page, IReadOnlyList<string> ProfileKeys);
