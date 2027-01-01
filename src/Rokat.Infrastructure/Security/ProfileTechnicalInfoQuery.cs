using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Reads bounded per-profile storage and active moderation summaries for administrator views.</summary>
public sealed class ProfileTechnicalInfoQuery(RokatDbContext database)
{
    /// <summary>Counts authored non-deleted channel messages visible through the supplied channel scope.</summary>
    public Task<long> ReadMessageCountAsync(Guid userId, IReadOnlyCollection<Guid>? visibleChannelIds,
        CancellationToken cancellationToken = default)
    {
        var messages = database.Messages.AsNoTracking().Where(message =>
            message.AuthorId == userId && !message.IsDeleted);
        if (visibleChannelIds is not null)
            messages = messages.Where(message => visibleChannelIds.Contains(message.ChannelId));
        return messages.LongCountAsync(cancellationToken);
    }

    /// <summary>Aggregates owned physical files once, generated previews separately, and profile image sizes.</summary>
    public async Task<IReadOnlyList<ProfileStorageCategoryTotal>> ReadStorageTotalsAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        await using var command = database.Database.GetDbConnection().CreateCommand();
        var userParameter = command.CreateParameter();
        userParameter.ParameterName = "@userId";
        userParameter.Value = userId;
        var totalsType = database.Database.IsSqlite() ? "INTEGER" : "SIGNED";
        return await database.Database.SqlQueryRaw<ProfileStorageCategoryTotal>(CreateStorageTotalsSql(totalsType),
            userParameter).ToListAsync(cancellationToken);
    }

    /// <summary>Reads a current profile timeout and unrevoked, unexpired room restrictions.</summary>
    public async Task<ProfileActiveRestrictions> ReadActiveRestrictionsAsync(Guid userId, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var timeout = await database.MemberTimeouts.AsNoTracking()
            .Where(item => item.UserId == userId && item.ExpiresAt > now)
            .Select(item => new ProfileActiveTimeout(item.ExpiresAt!.Value, item.Reason))
            .SingleOrDefaultAsync(cancellationToken);

        var voice = await database.MediaRestrictions.AsNoTracking()
            .Where(item => item.UserId == userId && item.RevokedAt == null &&
                           (item.ExpiresAt == null || item.ExpiresAt > now))
            .OrderBy(item => item.ChannelId)
            .Select(item => new ProfileActiveVoiceRestriction(item.ChannelId, item.DenyJoin,
                item.DeniedSources, item.ExpiresAt, item.Reason))
            .ToArrayAsync(cancellationToken);

        return new ProfileActiveRestrictions(timeout, voice);
    }

    private static string CreateStorageTotalsSql(string totalsType)
    {
        return $"""
                SELECT CASE WHEN i.`Category` = 'profiles' THEN i.`ChannelName` ELSE i.`Category` END AS `StorageCategory`,
                       COUNT(*) AS `FileCount`, CAST(SUM(i.`Size`) AS {totalsType}) AS `Bytes`
                FROM ({FileStorageInventory.ForProfileSql}) AS i
                GROUP BY `StorageCategory`
                """;
    }
}

public sealed record ProfileStorageCategoryTotal(string StorageCategory, long FileCount, long Bytes);

public sealed record ProfileActiveTimeout(DateTimeOffset ExpiresAt, string? Reason);

public sealed record ProfileActiveVoiceRestriction(
    Guid ChannelId,
    bool DenyJoin,
    MediaPublishSources DeniedSources,
    DateTimeOffset? ExpiresAt,
    string? Reason);

public sealed record ProfileActiveRestrictions(
    ProfileActiveTimeout? Timeout,
    IReadOnlyList<ProfileActiveVoiceRestriction> VoiceRestrictions);
