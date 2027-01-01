using System.Text.Json;

namespace Rokat.Domain.Security;

/// <summary>Durable idempotency receipt for an administrator ban command.</summary>
public sealed class BanCommandReceipt
{
    private BanCommandReceipt()
    {
    }

    public BanCommandReceipt(Guid requestId, string operation, string payloadHash, Guid banId, DateTimeOffset createdAt)
    {
        Id = requestId;
        Operation = operation;
        PayloadHash = payloadHash;
        BanId = banId;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }
    public string Operation { get; private set; } = string.Empty;
    public string PayloadHash { get; private set; } = string.Empty;
    public Guid BanId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string RevokedSessionIdsJson { get; private set; } = "[]";

    public IReadOnlyList<Guid> GetRevokedSessionIds()
    {
        return JsonSerializer.Deserialize<Guid[]>(RevokedSessionIdsJson) ?? [];
    }

    public void SetRevokedSessionIds(IEnumerable<Guid> sessionIds)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        RevokedSessionIdsJson = JsonSerializer.Serialize(sessionIds.Distinct().Order().ToArray());
    }
}
