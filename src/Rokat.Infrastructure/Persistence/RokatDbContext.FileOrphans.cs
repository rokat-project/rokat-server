using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Files;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps persistent orphan observations without assigning a recoverable file identity to a hashed physical key.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<OrphanFileObject> OrphanFileObjects => Set<OrphanFileObject>();

    private static void ConfigureFileOrphans(ModelBuilder model,
        ValueConverter<DateTimeOffset, long> unixMilliseconds)
    {
        var orphans = model.Entity<OrphanFileObject>();
        orphans.HasKey(x => x.StorageKey);
        orphans.Property(x => x.StorageKey).HasMaxLength(64).IsRequired();
        orphans.Property(x => x.FirstDetectedAt).HasConversion(unixMilliseconds);
        orphans.Property(x => x.LastWriteAt).HasConversion(unixMilliseconds);
        orphans.Property(x => x.RetryAfter).HasConversion(new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.ToUniversalTime().ToUnixTimeMilliseconds() : null,
            value => value.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null));
        orphans.HasIndex(x => new { x.FirstDetectedAt, x.StorageKey });
    }
}
