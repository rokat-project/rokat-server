using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Persistence;

public sealed partial class RokatDbContext
{
    public DbSet<BotInstallationIntent> BotInstallationIntents => Set<BotInstallationIntent>();
    public DbSet<BotInstallation> BotInstallations => Set<BotInstallation>();
    public DbSet<BotServiceTrust> BotServiceTrust => Set<BotServiceTrust>();
    public DbSet<BotCredential> BotCredentials => Set<BotCredential>();
    public DbSet<BotSession> BotSessions => Set<BotSession>();
    public DbSet<BotCommandReceipt> BotCommandReceipts => Set<BotCommandReceipt>();

    private static void ConfigureBots(ModelBuilder model, ValueConverter<DateTimeOffset, long> time,
        ValueConverter<DateTimeOffset?, long?> nullableTime)
    {
        var intent = model.Entity<BotInstallationIntent>();
        intent.ToTable("BotInstallationIntents");
        intent.HasKey(x => x.Id);
        intent.Property(x => x.Version).IsConcurrencyToken();
        intent.Property(x => x.ApplicationOrigin).HasMaxLength(2048);
        intent.Property(x => x.ObservedIdentityKey).HasMaxLength(124);
        var trust = model.Entity<BotServiceTrust>();
        trust.ToTable("BotServiceTrust");
        trust.HasKey(x => x.Origin);
        trust.Property(x => x.Origin).HasMaxLength(512);
        trust.Property(x => x.PublicKey).HasMaxLength(124).IsRequired();
        trust.HasIndex(x => x.ApplicationId);
        intent.Property(x => x.ManifestHash).HasMaxLength(64);
        intent.Property(x => x.RequestHash).HasMaxLength(64);
        intent.Property(x => x.DisplayName).HasMaxLength(128);
        intent.Property(x => x.CommandNamespace).HasMaxLength(32);
        intent.Property(x => x.CodeChallenge).HasMaxLength(43);
        intent.Property(x => x.RemoteRequestId).HasMaxLength(128);
        intent.Property(x => x.ExchangeProofHash).HasMaxLength(64);
        intent.Property(x => x.CreatedAt).HasConversion(time);
        intent.Property(x => x.ExpiresAt).HasConversion(time);
        intent.Property(x => x.NextAttemptAt).HasConversion(time);
        intent.Property(x => x.ReceiptExpiresAt).HasConversion(nullableTime);
        intent.HasIndex(x => new { x.ActorId, x.RequestId }).IsUnique();
        intent.HasIndex(x => new { x.State, x.NextAttemptAt });

        var installation = model.Entity<BotInstallation>();
        installation.ToTable("BotInstallations");
        installation.HasKey(x => x.Id);
        installation.Property(x => x.CommandNamespace).HasMaxLength(32);
        installation.Property(x => x.NamespaceKey).HasMaxLength(32);
        installation.HasIndex(x => x.NamespaceKey).IsUnique();
        installation.HasIndex(x => x.BotProfileId).IsUnique();
        installation.Property(x => x.Version).IsConcurrencyToken();
        installation.Property(x => x.ManageableRoleIdsJson).HasColumnType("TEXT");
        installation.Property(x => x.ApplicationOrigin).HasMaxLength(2048);
        installation.Property(x => x.ManifestHash).HasMaxLength(64);
        installation.Property(x => x.ProposedManifestHash).HasMaxLength(64);
        installation.Property(x => x.InstalledAt).HasConversion(time);
        installation.Property(x => x.LastActivityAt).HasConversion(nullableTime);

        var credential = model.Entity<BotCredential>();
        credential.ToTable("BotCredentials");
        credential.HasKey(x => x.Id);
        credential.Property(x => x.CreatedAt).HasConversion(time);
        credential.Property(x => x.RevokedAt).HasConversion(nullableTime);
        credential.HasIndex(x => x.InstallationId);
        credential.HasOne<BotInstallation>().WithMany().HasForeignKey(x => x.InstallationId)
            .OnDelete(DeleteBehavior.Cascade);
        var session = model.Entity<BotSession>();
        session.ToTable("BotSessions");
        session.HasKey(x => x.Id);
        session.Property(x => x.AccessTokenHash).HasMaxLength(256);
        session.Property(x => x.ExpiresAt).HasConversion(time);
        session.Property(x => x.PreviousAccessExpiresAt).HasConversion(nullableTime);
        session.Property(x => x.RevokedAt).HasConversion(nullableTime);
        session.Property(x => x.LastActivityAt).HasConversion(time);
        session.Property(x => x.ApplicationLeaseExpiresAt).HasConversion(nullableTime);
        session.HasIndex(x => x.AccessTokenHash).IsUnique();
        session.HasIndex(x => x.InstallationId);
        session.HasOne<BotInstallation>().WithMany().HasForeignKey(x => x.InstallationId)
            .OnDelete(DeleteBehavior.Cascade);
        var receipt = model.Entity<BotCommandReceipt>();
        receipt.ToTable("BotCommandReceipts");
        receipt.HasKey(x => new { x.ActorId, x.RequestId });
        receipt.Property(x => x.Operation).HasMaxLength(128);
        receipt.Property(x => x.PayloadHash).HasMaxLength(64);
        receipt.Property(x => x.ExpiresAt).HasConversion(time);
        receipt.HasIndex(x => x.ExpiresAt);
    }
}
