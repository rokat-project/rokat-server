using Rokat.Application.Media;
using Rokat.Contracts;

namespace Rokat.Application.Security;

public sealed record ProfileAdminRemovalCommand(Guid RequestId, Guid UserId, Guid ActorSessionId);

public sealed record ProfileAdminRemovalResult(IReadOnlyList<Guid> Sessions, string? AvatarKey, string? BannerKey,
    bool Removed);

/// <summary>Provides a private diagnostic field for post-commit profile removal failures.</summary>
public static class ProfileAdminRemovalDiagnostics
{
    public const string FailedPhasesDataKey = "Rokat.ProfileAdminRemoval.FailedPhases";
}

/// <summary>Removes one member profile and returns the sessions requiring transport revocation.</summary>
public interface IProfileAdminRemovalStore
{
    Task<ProfileAdminRemovalResult> RemoveAsync(ProfileAdminRemovalCommand command, DateTimeOffset now,
        CancellationToken cancellationToken);
}

/// <summary>Completes profile-media cleanup after durable profile removal.</summary>
public interface IProfileAdminRemovalCleanup
{
    Task CompleteAsync(ProfileAdminRemovalResult result, CancellationToken cancellationToken);
}

/// <summary>Revokes a member profile after a durable administrator request and disconnects all live sessions.</summary>
public sealed class ProfileAdminRemovalService(
    IProfileAdminRemovalStore store,
    IProfileAdminRemovalCleanup cleanup,
    IRealtimeConnectionRegistry realtime,
    IMediaSessionStore media,
    TimeProvider clock)
{
    public async Task RemoveAsync(ProfileAdminRemovalCommand command, CancellationToken cancellationToken = default)
    {
        if (command.RequestId == Guid.Empty || command.UserId == Guid.Empty || command.ActorSessionId == Guid.Empty)
            throw new ArgumentException("The request, profile and administrator identities are required.");

        var result = await store.RemoveAsync(command, clock.GetUtcNow(), cancellationToken);
        // The profile, credentials and all current sessions are already retired in the database transaction.
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var phases = new (string Name, Task Work)[]
        {
            ("DisconnectSessions", DisconnectAsync()),
            ("RevokeMediaSessions", media.RevokeForKickAsync(result.Sessions, completion.Token)),
            ("CleanupProfileMedia", cleanup.CompleteAsync(result, completion.Token))
        };
        try
        {
            await Task.WhenAll(phases.Select(phase => phase.Work));
        }
        catch (Exception exception)
        {
            var failedPhases = phases.Where(phase => !phase.Work.IsCompletedSuccessfully)
                .Select(phase => phase.Name).ToArray();
            if (failedPhases.Length > 0)
                exception.Data[ProfileAdminRemovalDiagnostics.FailedPhasesDataKey] = string.Join(".", failedPhases);
            throw;
        }

        return;

        async Task DisconnectAsync()
        {
            if (result is { Removed: true, Sessions.Count: > 0 })
                await realtime.NotifyModerationSessionsAsync(result.Sessions,
                    new MemberModerationNotice(command.RequestId, [MemberModerationNoticeKind.ProfileRemoved]), CancellationToken.None);
            await Task.WhenAll(result.Sessions.Select(id =>
                realtime.DisconnectSessionAsync(id, ApiErrorCodes.Kicked, completion.Token)));
        }
    }
}
