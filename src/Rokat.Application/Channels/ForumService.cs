using Rokat.Application.Security;
using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

/// <summary>Persistence boundary for authorized forum queries and atomic idempotent forum commands.</summary>
public interface IForumStore
{
    Task<ForumSettingsDto> GetSettingsAsync(Guid userId, Guid forumId, CancellationToken ct);

    Task<ForumSettingsDto> UpdateSettingsAsync(SessionPrincipal actor, Guid forumId, UpdateForumSettingsRequest request,
        CancellationToken ct);

    /// <summary>Lists authorized topics using the normalized query and tag from the service.</summary>
    Task<ForumPostPage> ListAsync(Guid userId, Guid forumId, ForumSortOrder? sort, string? query, bool? archived,
        string? cursor, int limit, CancellationToken ct, string? tag = null,
        ForumSortDirection direction = ForumSortDirection.Descending);

    Task<ForumPostDto> GetAsync(Guid userId, Guid postId, CancellationToken ct);

    /// <summary>Projects the authorized topic for delivery or replay without recording a visit.</summary>
    Task<ForumPostDto> ReadSnapshotAsync(Guid userId, Guid postId, CancellationToken ct);

    Task<ForumPostDto> CreateAsync(SessionPrincipal actor, Guid forumId, CreateForumPostRequest request,
        CancellationToken ct);

    Task<ForumPostDto> UpdateAsync(SessionPrincipal actor, Guid postId, UpdateForumPostRequest request,
        CancellationToken ct);

    Task<ForumPostDto> ChangeStateAsync(SessionPrincipal actor, Guid postId, ChangeForumPostStateRequest request,
        CancellationToken ct);

    Task DeleteAsync(SessionPrincipal actor, Guid postId, DeleteForumPostRequest request, CancellationToken ct);

    Task<IReadOnlyList<Guid>> DeleteForumAsync(SessionPrincipal actor, Guid forumId, DeleteForumRequest request,
        CancellationToken ct);

    Task ArchiveInactiveAsync(CancellationToken ct);
}

/// <summary>Validates forum request boundaries and delegates transactional authorization and persistence.</summary>
public sealed class ForumService(IForumStore store, IForumDeletionNotifier? deletionNotifier = null)
{
    public Task<ForumSettingsDto> GetSettingsAsync(Guid userId, Guid forumId, CancellationToken ct = default)
    {
        return store.GetSettingsAsync(userId, forumId, ct);
    }

    public Task<ForumSettingsDto> UpdateSettingsAsync(SessionPrincipal actor, Guid forumId,
        UpdateForumSettingsRequest request, CancellationToken ct = default)
    {
        RequireRequest(request.RequestId);
        return store.UpdateSettingsAsync(actor, forumId, request, ct);
    }

    public Task<ForumPostPage> ListAsync(Guid userId, Guid forumId, ForumSortOrder? sort, string? query, bool? archived,
        string? cursor, int limit, string? tag = null,
        ForumSortDirection direction = ForumSortDirection.Descending, CancellationToken ct = default)
    {
        if (query?.Length > 200 || cursor?.Length > 2048 || (sort is not null && !Enum.IsDefined(sort.Value)) ||
            !Enum.IsDefined(direction))
            throw new TextChannelException("InvalidRequest", "The forum query is invalid.");
        var normalizedTag = string.IsNullOrWhiteSpace(tag)
            ? null
            : ChannelRuleErrors.Apply(() => ForumTags.Normalize([tag], 1)[0]);
        return store.ListAsync(userId, forumId, sort, query?.Trim(), archived, cursor,
            Math.Clamp(limit <= 0 ? 30 : limit, 1, 100), ct, normalizedTag, direction);
    }

    public Task<ForumPostDto> GetAsync(Guid userId, Guid postId, CancellationToken ct = default)
    {
        return store.GetAsync(userId, postId, ct);
    }

    public Task<ForumPostDto> ReadSnapshotAsync(Guid userId, Guid postId, CancellationToken ct = default)
    {
        return store.ReadSnapshotAsync(userId, postId, ct);
    }

    public Task<ForumPostDto> CreateAsync(SessionPrincipal actor, Guid forumId, CreateForumPostRequest request,
        CancellationToken ct = default)
    {
        RequireRequest(request.RequestId);
        return store.CreateAsync(actor, forumId, request, ct);
    }

    public Task<ForumPostDto> UpdateAsync(SessionPrincipal actor, Guid postId, UpdateForumPostRequest request,
        CancellationToken ct = default)
    {
        RequireRequest(request.RequestId);
        return store.UpdateAsync(actor, postId, request, ct);
    }

    public Task<ForumPostDto> ChangeStateAsync(SessionPrincipal actor, Guid postId, ChangeForumPostStateRequest request,
        CancellationToken ct = default)
    {
        RequireRequest(request.RequestId);
        return store.ChangeStateAsync(actor, postId, request, ct);
    }

    public Task DeleteAsync(SessionPrincipal actor, Guid postId, DeleteForumPostRequest request,
        CancellationToken ct = default)
    {
        RequireRequest(request.RequestId);
        return store.DeleteAsync(actor, postId, request, ct);
    }

    public async Task DeleteForumAsync(SessionPrincipal actor, Guid forumId, DeleteForumRequest request,
        CancellationToken ct = default)
    {
        RequireRequest(request.RequestId);
        var removedScopes = await store.DeleteForumAsync(actor, forumId, request, ct);
        if (deletionNotifier is not null) await deletionNotifier.DeletedAsync(forumId, removedScopes, ct);
    }

    private static void RequireRequest(Guid id)
    {
        if (id == Guid.Empty) throw new TextChannelException("InvalidRequest", "A command identity is required.");
    }
}

/// <summary>Invalidates transient forum subscriptions after their durable channel and topics have been removed.</summary>
public interface IForumDeletionNotifier
{
    Task DeletedAsync(Guid forumId, IReadOnlyList<Guid> removedScopes, CancellationToken ct);
}
