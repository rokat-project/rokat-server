namespace Rokat.Domain.Security;

/// <summary>Persistent singleton row used only to serialize idempotent ban and kick command receipts.</summary>
public sealed class BanCommandLock
{
    private BanCommandLock()
    {
    }

    public int Id { get; private set; }
    public long Version { get; private set; }
}
