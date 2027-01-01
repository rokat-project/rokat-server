namespace Rokat.Infrastructure.Persistence;

/// <summary>Remembers which profile revision was cleared automatically by decoration retention.</summary>
internal sealed class ProfileDecorationExpiration
{
    public Guid UserId { get; set; }
    public long ProfileVersion { get; set; }
}
