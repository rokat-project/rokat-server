using Rokat.Application.Channels;
using Rokat.Domain.Files;

namespace Rokat.Application.Files;

/// <summary>Translates file-domain refusals into application failures at the transport boundary.</summary>
public static class FileRuleErrors
{
    public static TextChannelException ToApplicationException(FileRuleException exception)
    {
        return new TextChannelException(
            exception.Failure switch
            {
                FileRuleFailure.Forbidden => ApiErrorCodes.Forbidden,
                FileRuleFailure.SourceUnavailable => ApiErrorCodes.FileSourceUnavailable,
                FileRuleFailure.Conflict => ApiErrorCodes.Conflict,
                FileRuleFailure.ParentNotFound => ApiErrorCodes.FileNotFound,
                FileRuleFailure.InvalidParent => ApiErrorCodes.FolderInvalid,
                FileRuleFailure.DepthExceeded => ApiErrorCodes.FolderDepthExceeded,
                FileRuleFailure.FolderNotEmpty => ApiErrorCodes.FolderNotEmpty,
                FileRuleFailure.UploadExpired => ApiErrorCodes.FileUploadExpired,
                FileRuleFailure.FileCountExceeded => ApiErrorCodes.FileCountExceeded,
                FileRuleFailure.FileSumExceeded => ApiErrorCodes.FileSumExceeded,
                FileRuleFailure.UploadRateLimited => ApiErrorCodes.RateLimited,
                _ => ApiErrorCodes.InvalidRequest
            }, exception.Message, exception);
    }
}
