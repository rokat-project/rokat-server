using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Finds originals without live publications or unfinished uploads inside the caller's file-reference transaction.</summary>
internal static class FileObjectReferences
{
    internal static IQueryable<FileObject> Unreferenced(RokatDbContext database, DateTimeOffset now)
    {
        var temporaryFiles = Bots.BotPrivateMessageStore.Shared.ReferencedFiles(DateTimeOffset.UtcNow);
        var selectedFiles = database.BotSelectedFileGrants.Where(grant => grant.ExpiresAt > now)
            .Select(grant => grant.FileId);
        return database.FileObjects.Where(file => !temporaryFiles.Contains(file.FileId) &&
                                                  !selectedFiles.Contains(file.FileId) &&
                                                  !database.CatalogFiles.Any(reference =>
                                                      reference.FileId == file.FileId) &&
                                                  !database.ServerEmojis.Any(reference =>
                                                      reference.FileId == file.FileId && reference.DeletedAt == null) &&
                                                  !database.MessageAttachments.Any(reference =>
                                                      reference.FileId == file.FileId) &&
                                                  !database.BotResultAttachments.Any(reference =>
                                                      reference.FileId == file.FileId) &&
                                                  !database.FileUploads.Any(reference =>
                                                      reference.FileId == file.FileId &&
                                                      (reference.State == FileUploadState.Active ||
                                                       reference.State == FileUploadState.Completing)));
    }
}
