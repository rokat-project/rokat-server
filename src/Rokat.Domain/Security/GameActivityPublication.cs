namespace Rokat.Domain.Security;

/// <summary>Owns the validated game information published by an authenticated connection.</summary>
public sealed record GameActivityValue
{
    private GameActivityValue(string gameId, string name, DateTimeOffset? startedAt, string? details, string? state)
    {
        GameId = gameId;
        Name = name;
        StartedAt = startedAt;
        Details = details;
        State = state;
    }

    public string GameId { get; }
    public string Name { get; }
    public DateTimeOffset? StartedAt { get; }
    public string? Details { get; }
    public string? State { get; }

    public static GameActivityValue Create(string gameId, string name, DateTimeOffset? startedAt, string? details,
        string? state, DateTimeOffset now)
    {
        if (!Valid(gameId, true) || !Valid(name, true) || !Valid(details) || !Valid(state) ||
            startedAt > now + TimeSpan.FromMinutes(5) || startedAt < now - TimeSpan.FromDays(365))
            throw new ArgumentException("Game activity fields are invalid.");
        return new GameActivityValue(gameId, name, startedAt, details, state);
    }

    private static bool Valid(string? value, bool required = false)
    {
        return (!required || !string.IsNullOrWhiteSpace(value)) &&
               (value is null || (value.Length <= 128 && !value.Any(char.IsControl)));
    }
}

/// <summary>Preserves a connection's identity, publication lease and last nonempty update for rate limiting.</summary>
public sealed record GameActivityPublication
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan MinimumUpdateInterval = TimeSpan.FromSeconds(1);

    private GameActivityPublication(Guid userId, Guid sessionId, GameActivityValue? activity,
        DateTimeOffset updatedAt, DateTimeOffset expiresAt)
    {
        UserId = userId;
        SessionId = sessionId;
        Activity = activity;
        UpdatedAt = updatedAt;
        ExpiresAt = expiresAt;
    }

    public Guid UserId { get; }
    public Guid SessionId { get; }
    public GameActivityValue? Activity { get; }
    public DateTimeOffset UpdatedAt { get; }
    public DateTimeOffset ExpiresAt { get; }

    public static bool TryUpdate(GameActivityPublication? previous, Guid userId, Guid sessionId,
        GameActivityValue? activity, DateTimeOffset now, out GameActivityPublication? publication)
    {
        if (userId == Guid.Empty || sessionId == Guid.Empty)
            throw new ArgumentException("An authenticated identity is required.");
        if (previous is not null && (previous.UserId != userId || previous.SessionId != sessionId))
            throw new InvalidOperationException("A connection cannot change its identity.");
        publication = null;
        if (activity is null && previous is null) return true;
        if (activity is not null && previous is not null && now - previous.UpdatedAt < MinimumUpdateInterval)
            return false;
        var updatedAt = activity is null ? previous!.UpdatedAt : now;
        publication = new GameActivityPublication(userId, sessionId, activity, updatedAt,
            activity is null ? updatedAt + MinimumUpdateInterval : now + Lifetime);
        return true;
    }
}
