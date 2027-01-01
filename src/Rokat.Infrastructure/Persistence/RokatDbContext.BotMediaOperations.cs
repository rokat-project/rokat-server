using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps durable bot resource state and recovery constraints within the shared server database.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<BotMediaOperation> BotMediaOperations => Set<BotMediaOperation>();

    private static void ConfigureBotMediaOperations(ModelBuilder model, ValueConverter<DateTimeOffset, long> timestamp)
    {
        var operation = model.Entity<BotMediaOperation>();
        operation.HasKey(x => new { x.InstallationId, x.RequestId });
        operation.HasIndex(x => x.CreatedAt);
        operation.Property(x => x.Kind).HasMaxLength(32);
        operation.Property(x => x.Fingerprint).HasMaxLength(64);
        operation.Property(x => x.State).HasMaxLength(16);
        operation.Property(x => x.ErrorCode).HasMaxLength(64);
        operation.Property(x => x.CreatedAt).HasConversion(timestamp);
    }
}
