namespace Rokat.Domain.Operations;

/// <summary>Retains the first setup event until the official site acknowledges it.</summary>
public sealed class ServerInstallationOutbox
{
    private ServerInstallationOutbox() { }

    public ServerInstallationOutbox(string payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        Payload = payload;
    }

    public int Id { get; private set; } = 1;
    public string? Payload { get; private set; }
    public bool Rejected { get; private set; }

    /// <summary>Removes the event data after successful delivery while retaining the installation marker.</summary>
    public void ConfirmDelivery() => Payload = null;

    /// <summary>Retains an invalid event for offline diagnosis without retrying it indefinitely.</summary>
    public void Reject() => Rejected = true;
}
