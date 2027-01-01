namespace Rokat.Infrastructure.Network;

internal sealed class NetworkProfileRecord
{
    public Guid UserId { get; set; }
    public long Revision { get; set; }
    public Guid Generation { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public Guid? LastRequestId { get; set; }
    public byte[]? Locator { get; set; }
    public byte[]? ProofHash { get; set; }
    public byte[]? Payload { get; set; }
    public ICollection<NetworkProfileDeviceRecord> Devices { get; set; } = new List<NetworkProfileDeviceRecord>();
}

internal sealed class NetworkProfileDeviceRecord
{
    public Guid UserId { get; set; }
    public Guid DeviceId { get; set; }
    public byte[] PublicKey { get; set; } = [];
    public byte[] Envelope { get; set; } = [];
    public NetworkProfileRecord Profile { get; set; } = null!;
}

internal sealed class NetworkContributionRecord
{
    public Guid UserId { get; set; }
    public long Revision { get; set; }
    public bool Participating { get; set; }
    public long DecisionRevision { get; set; }
    public Guid? LastRequestId { get; set; }
    public byte[] Digest { get; set; } = [];
    public long SizeBytes { get; set; }
    public ICollection<NetworkContributionEntryRecord> Entries { get; set; } = new List<NetworkContributionEntryRecord>();
}

internal sealed class NetworkContributionEntryRecord
{
    public Guid UserId { get; set; }
    public int Position { get; set; }
    public byte[] Value { get; set; } = [];
    public Guid ShuffleId { get; set; }
    public NetworkContributionRecord Contribution { get; set; } = null!;
}
