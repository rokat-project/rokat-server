using Rokat.Domain.Files;

namespace Rokat.Infrastructure.Files;

/// <summary>Shares the exact physical asset categories between storage reports and administrative cleanup.</summary>
public static class FileStorageInventory
{
    public static IReadOnlyList<string> Categories { get; } = Array.AsReadOnly(["catalog", "attachments", "voice", "emojis", "profiles", "previews", "unpublished"]);

    public static string Sql { get; } = CreateSql();

    internal static string ForProfileSql { get; } = CreateSql(onlyProfile: true);

    private static string CreateSql(bool onlyProfile = false)
    {
        const string references = """
                                  LEFT JOIN `CatalogFiles` AS catalog ON catalog.`CatalogFileId` = (
                                      SELECT c.`CatalogFileId` FROM `CatalogFiles` AS c WHERE c.`FileId` = f.`FileId` LIMIT 1)
                                  LEFT JOIN `MessageAttachments` AS attachment ON attachment.`AttachmentId` = (
                                      SELECT a.`AttachmentId` FROM `MessageAttachments` AS a
                                      JOIN `Messages` AS m ON m.`Id` = a.`MessageId`
                                      JOIN `Channels` AS ch ON ch.`Id` = m.`ChannelId`
                                      WHERE a.`FileId` = f.`FileId` AND m.`IsDeleted` = 0 LIMIT 1)
                                  LEFT JOIN `Messages` AS message ON message.`Id` = attachment.`MessageId`
                                  LEFT JOIN `Channels` AS channel ON channel.`Id` = message.`ChannelId`
                                  LEFT JOIN `ServerEmojis` AS emoji ON emoji.`Id` = (
                                      SELECT e.`Id` FROM `ServerEmojis` AS e
                                      WHERE e.`FileId` = f.`FileId` AND e.`DeletedAt` IS NULL LIMIT 1)
                                  LEFT JOIN `FileUploads` AS upload ON upload.`UploadId` = (
                                      SELECT u.`UploadId` FROM `FileUploads` AS u WHERE u.`FileId` = f.`FileId` LIMIT 1)
                                  """;
        const string name =
            "COALESCE(catalog.`DisplayName`, attachment.`DisplayName`, emoji.`Name`, upload.`OriginalFileName`, SUBSTR(REPLACE(LOWER(f.`FileId`), '-', ''), 1, 8))";
        var fileOwnerFilter = onlyProfile ? " AND f.`UploadedByUserId` = @userId" : "";
        var profileFilter = onlyProfile ? " AND profile.`Id` = @userId" : "";
        return $"""
                SELECT f.`FileId` AS `Id`, {name} AS `Name`,
                    CASE WHEN catalog.`CatalogFileId` IS NOT NULL THEN 'catalog'
                         WHEN attachment.`AttachmentId` IS NOT NULL AND message.`Kind` = {(int)MessageKind.Voice} THEN 'voice'
                         WHEN attachment.`AttachmentId` IS NOT NULL THEN 'attachments'
                         WHEN emoji.`Id` IS NOT NULL THEN 'emojis' ELSE 'unpublished' END AS `Category`,
                    f.`Size`, f.`UploadedByUserId` AS `OwnerId`, channel.`Name` AS `ChannelName`, f.`CreatedAt`,
                    NULL AS `ProfileKey`, 0 AS `AssetOrder`
                FROM `FileObjects` AS f
                {references}
                WHERE f.`State` = {(int)FileObjectState.Ready}{fileOwnerFilter}
                UNION ALL
                SELECT f.`FileId`, {name}, 'previews', COALESCE(f.`PreviewSize`, 0), f.`UploadedByUserId`, NULL,
                    f.`CreatedAt`, NULL, 0
                FROM `FileObjects` AS f
                {references}
                WHERE f.`State` = {(int)FileObjectState.Ready} AND f.`PreviewUsesOriginal` = 0
                    AND f.`PreviewStorageKey` IS NOT NULL AND f.`PreviewStorageKey` <> ''{fileOwnerFilter}
                UNION ALL
                SELECT profile.`Id`, profile.`DisplayName`, 'profiles', profile.`AvatarSize`, profile.`Id`, 'avatar', NULL,
                    profile.`AvatarStorageKey`, 0
                FROM `Users` AS profile WHERE profile.`AvatarStorageKey` IS NOT NULL{profileFilter}
                UNION ALL
                SELECT profile.`Id`, profile.`DisplayName`, 'profiles', profile.`BannerSize`, profile.`Id`, 'banner', NULL,
                    profile.`BannerStorageKey`, 1
                FROM `Users` AS profile WHERE profile.`BannerStorageKey` IS NOT NULL{profileFilter}
                """;
    }
}
