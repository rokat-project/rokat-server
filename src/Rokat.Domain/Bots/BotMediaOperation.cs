namespace Rokat.Domain.Bots;

/// <summary>Owns the durable identity and outcome of a machine media mutation without persisting a room token.</summary>
public sealed class BotMediaOperation
{
    private BotMediaOperation()
    {
    }

    public BotMediaOperation(Guid installationId, Guid requestId, Guid sessionId, long generation,
        string kind, string fingerprint, DateTimeOffset now)
    {
        InstallationId = installationId;
        RequestId = requestId;
        SessionId = sessionId;
        AuthorizationGeneration = generation;
        Kind = kind;
        Fingerprint = fingerprint;
        CreatedAt = now;
    }

    public Guid InstallationId { get; private set; }
    public Guid RequestId { get; private set; }
    public Guid SessionId { get; private set; }
    public long AuthorizationGeneration { get; private set; }
    public string Kind { get; private set; } = "";
    public string Fingerprint { get; private set; } = "";
    public string State { get; private set; } = "Pending";
    public Guid? AdmissionId { get; private set; }
    public string? ErrorCode { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Complete(Guid? admissionId)
    {
        if (State != "Pending")
            throw new BotRuleException("BotRequestConflict", "The media operation is already terminal.");
        AdmissionId = admissionId;
        State = "Completed";
    }

    public void Fail(string code)
    {
        if (State != "Pending") return;
        State = "Failed";
        ErrorCode = code;
    }
}
