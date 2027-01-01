using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Files;

namespace Rokat.Server.Files;

/// <summary>Formats file API results, download headers and storage errors.</summary>
internal static partial class FileEndpointSupport
{
    [GeneratedRegex(@"[^\w .()\[\]-]", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeHeaderChars();

    internal static FileFolderDto ToDto(FileFolder x)
    {
        return new FileFolderDto(x.FolderId, x.ParentFolderId, x.Name, x.OwnerUserId,
            x.CreatedAt, x.UpdatedAt, x.Version);
    }

    internal static CatalogFileDto ToDto(CatalogFile x, FileObject f)
    {
        return new CatalogFileDto(x.CatalogFileId, x.FileId, x.FolderId,
            x.DisplayName, "application/octet-stream", f.Size, x.PublishedByUserId, x.PublishedAt, x.Version,
            f.PreviewWidth, f.PreviewHeight, f.IsAnimated);
    }

    internal static EntityTagHeaderValue ImageEntityTag(HttpContext context, string version)
    {
        // File results evaluate preconditions only after the endpoint has checked the current permissions and reference.
        context.Response.Headers.CacheControl = "private, no-cache, must-revalidate";
        context.Response.Headers.Vary = "Authorization";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(version));
        return new EntityTagHeaderValue('"' + Convert.ToHexString(digest) + '"');
    }

    internal static Guid? ParseGuid(string? value)
    {
        return Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
    }

    internal static string SafeName(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "download" : UnsafeHeaderChars().Replace(value.Trim(), "_");
    }

    internal static Exception FileError(string code, string message)
    {
        return new TextChannelException(code, message);
    }

    internal static Exception MapException(Exception exception)
    {
        return exception switch
        {
            FileStorageQuotaExceededException => new TextChannelException(ApiErrorCodes.FileQuotaExceeded,
                "The file storage quota is exhausted.", exception),
            ArgumentOutOfRangeException => new TextChannelException(ApiErrorCodes.FileTooLarge,
                "The file exceeds the configured limit.", exception),
            ArgumentException => new TextChannelException(ApiErrorCodes.InvalidRequest, "The file request is invalid.",
                exception),
            _ => exception
        };
    }
}
