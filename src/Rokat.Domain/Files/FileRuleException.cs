namespace Rokat.Domain.Files;

public enum FileRuleFailure
{
    InvalidRequest,
    Forbidden,
    SourceUnavailable,
    Conflict,
    ParentNotFound,
    InvalidParent,
    DepthExceeded,
    FolderNotEmpty,
    UploadExpired,
    FileCountExceeded,
    FileSumExceeded,
    UploadRateLimited
}

/// <summary>Reports a file-domain rejection without depending on transport error codes.</summary>
public sealed class FileRuleException(FileRuleFailure failure, string message) : InvalidOperationException(message)
{
    public FileRuleFailure Failure { get; } = failure;
}
