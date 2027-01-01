using Rokat.Application.Media;
using Rokat.Contracts;

namespace Rokat.Application.Security;

public sealed record ProfileKickCommand(Guid RequestId, Guid UserId, Guid ActorSessionId);
public sealed record ProfileKickResult(IReadOnlyList<Guid> Sessions, bool Replayed);

/// <summary>Associates committed moderation failures with their incomplete transport revocation phases.</summary>
public static class PostCommitModerationDiagnostics
{
    public const string FailedPhasesDataKey = "Rokat.PostCommitModeration.FailedPhases";

    public static async Task ObserveAsync(Func<Task> disconnectSessions, Func<Task> revokeMediaSessions)
    {
        const string disconnectPhase = "DisconnectSessions";
        const string mediaPhase = "RevokeMediaSessions";
        var disconnect = Start(disconnectSessions, disconnectPhase);
        var media = Start(revokeMediaSessions, mediaPhase);
        try
        {
            await Task.WhenAll(disconnect, media);
        }
        catch (Exception exception)
        {
            exception.Data[FailedPhasesDataKey] = disconnect.IsCompletedSuccessfully
                ? mediaPhase
                : media.IsCompletedSuccessfully
                    ? disconnectPhase
                    : disconnectPhase + "." + mediaPhase;
            throw;
        }
    }

    private static Task Start(Func<Task> operation, string phase)
    {
        try
        {
            return operation();
        }
        catch (Exception exception)
        {
            exception.Data[FailedPhasesDataKey] = phase;
            throw;
        }
    }
}

/// <summary>Persists a session-only removal without changing profile credentials, roles or bans.</summary>
public interface IProfileKickStore
{
    Task<ProfileKickResult> KickAsync(ProfileKickCommand command, DateTimeOffset now,
        CancellationToken cancellationToken);
}

/// <summary>Revokes current profile sessions and removes their live text and media connections.</summary>
public sealed class ProfileKickService(
    IProfileKickStore store,
    IRealtimeConnectionRegistry realtime,
    IMediaSessionStore media,
    TimeProvider clock)
{
    public async Task KickAsync(ProfileKickCommand command, CancellationToken cancellationToken = default)
    {
        if (command.RequestId == Guid.Empty || command.UserId == Guid.Empty || command.ActorSessionId == Guid.Empty)
            throw new ArgumentException("The request, profile and administrator identities are required.");
        var result = await store.KickAsync(command, clock.GetUtcNow(), cancellationToken);
        // Durable revocation is already committed; both transports must be asked to remove existing connections.
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await PostCommitModerationDiagnostics.ObserveAsync(
            DisconnectAsync, () => media.RevokeForKickAsync(result.Sessions, completion.Token));

        return;

        async Task DisconnectAsync()
        {
            if (result is { Replayed: false, Sessions.Count: > 0 })
                await realtime.NotifyModerationSessionsAsync(result.Sessions,
                    new MemberModerationNotice(command.RequestId, [MemberModerationNoticeKind.ServerKicked]), CancellationToken.None);
            await Task.WhenAll(result.Sessions.Select(id =>
                realtime.DisconnectSessionAsync(id, ApiErrorCodes.Kicked, completion.Token)));
        }
    }
}
