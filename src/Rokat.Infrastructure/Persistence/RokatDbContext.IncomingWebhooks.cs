using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps durable bot resource state and recovery constraints within the shared server database.</summary>
public sealed partial class RokatDbContext
{
    public DbSet<IncomingWebhook> IncomingWebhooks => Set<IncomingWebhook>();

    private static void ConfigureIncomingWebhooks(ModelBuilder model, ValueConverter<DateTimeOffset, long> timestamp)
    {
        var webhook = model.Entity<IncomingWebhook>();
        webhook.HasKey(x => x.Id);
        webhook.Property(x => x.Version).IsConcurrencyToken();
        webhook.Property(x => x.Name).HasMaxLength(128);
        webhook.Property(x => x.Token).HasMaxLength(64);
        webhook.Property(x => x.CreatedAt).HasConversion(timestamp);
        webhook.HasIndex(x => x.ProfileId).IsUnique();
        webhook.HasIndex(x => x.RoleId).IsUnique();
        webhook.HasIndex(x => x.ChannelId);
        webhook.Ignore(x => x.PermissionCap);
    }
}
