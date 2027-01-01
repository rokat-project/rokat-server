using Microsoft.Extensions.Logging;
using Rokat.Application.Security;

namespace Rokat.Infrastructure.Security;

/// <summary>Deletes derived avatar files after profile retirement while file-object deletion intents run independently.</summary>
public sealed class EfProfileAdminRemovalCleanup(
    AvatarFileStorage avatars,
    ILogger<EfProfileAdminRemovalCleanup> logger) : IProfileAdminRemovalCleanup
{
    public Task CompleteAsync(ProfileAdminRemovalResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delete(result.AvatarKey);
        Delete(result.BannerKey);
        return Task.CompletedTask;
    }

    private void Delete(string? key)
    {
        if (key is null) return;
        try
        {
            avatars.Delete(key);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                "Post-commit cleanup failure. Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType}",
                "ProfileAdminRemoval", "PostCommitCleanupProfileMedia", exception.GetType().FullName);
        }
    }
}
