using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Security;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Maps uploaded objects, file catalogs and message attachments.</summary>
internal static class FileStorageModelConfiguration
{
    internal static void ConfigureFileStorage(ModelBuilder modelBuilder,
        ValueConverter<DateTimeOffset, long> unixMilliseconds,
        ValueConverter<DateTimeOffset?, long?> nullableUnixMilliseconds)
    {
        var fileObjects = modelBuilder.Entity<FileObject>();
        fileObjects.ToTable("FileObjects");
        fileObjects.HasKey(x => x.FileId);
        fileObjects.Property(x => x.StorageKey).HasMaxLength(128).IsRequired();
        fileObjects.Property(x => x.Size).IsRequired();
        fileObjects.Property(x => x.Sha256).HasMaxLength(128).IsRequired();
        fileObjects.Property(x => x.State).HasConversion<int>().IsRequired();
        fileObjects.Property(x => x.PreviewState).HasConversion<int>().IsRequired();
        fileObjects.Property(x => x.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        fileObjects.Property(x => x.DeletedAt).HasConversion(nullableUnixMilliseconds);
        fileObjects.HasIndex(x => new { x.State, x.DeletedAt, x.FileId });
        fileObjects.Property(x => x.PreviewStorageKey).HasMaxLength(128);
        fileObjects.Property(x => x.PreviewContentType).HasMaxLength(32);
        fileObjects.Property(x => x.PreviewNextAttemptAt).HasConversion(nullableUnixMilliseconds);
        fileObjects.HasIndex(x => x.StorageKey).IsUnique();
        fileObjects.HasIndex(x => new { x.UploadedByUserId, x.State });
        fileObjects.HasIndex(x => new { x.State, x.PreviewState, x.CreatedAt, x.FileId })
            .HasDatabaseName("IX_FileObjects_PreviewPending");
        fileObjects.HasIndex(x => new { x.State, x.PreviewNextAttemptAt, x.CreatedAt, x.FileId })
            .HasDatabaseName("IX_FileObjects_PreviewRetry");
        fileObjects.HasOne<User>().WithMany().HasForeignKey(x => x.UploadedByUserId).OnDelete(DeleteBehavior.Restrict);

        var fileUploads = modelBuilder.Entity<FileUpload>();
        fileUploads.ToTable("FileUploads");
        fileUploads.HasKey(x => x.UploadId);
        fileUploads.Property(x => x.TusId).HasMaxLength(256).IsRequired();
        fileUploads.Property(x => x.Purpose).HasConversion<int>().IsRequired();
        fileUploads.Property(x => x.OriginalChannelId);
        fileUploads.Property(x => x.OriginalFileName).HasMaxLength(255).IsRequired();
        fileUploads.Property(x => x.ContentType).HasMaxLength(255).IsRequired();
        fileUploads.Property(x => x.IdempotencyKey).HasMaxLength(128);
        fileUploads.Property(x => x.State).HasConversion<int>().IsRequired();
        fileUploads.Property(x => x.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        fileUploads.Property(x => x.LastActivityAt).HasConversion(unixMilliseconds).IsRequired();
        fileUploads.Property(x => x.ExpiresAt).HasConversion(unixMilliseconds).IsRequired();
        fileUploads.Property(x => x.TerminalAt).HasConversion(nullableUnixMilliseconds);
        fileUploads.Property(x => x.TransportDeletedAt).HasConversion(nullableUnixMilliseconds);
        fileUploads.HasIndex(x => new { x.State, x.TerminalAt, x.UploadId });
        fileUploads.HasIndex(x => x.TusId).IsUnique();
        fileUploads.HasIndex(x => new { x.UserId, x.IdempotencyKey }).IsUnique();
        fileUploads.HasIndex(x => new { x.UserId, x.State });
        fileUploads.HasIndex(x => x.ExpiresAt);
        fileUploads.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        fileUploads.HasOne<FileObject>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.SetNull);
        fileUploads.HasOne<Channel>().WithMany().HasForeignKey(x => x.ChannelId).OnDelete(DeleteBehavior.Restrict);

        var fileFolders = modelBuilder.Entity<FileFolder>();
        fileFolders.ToTable("FileFolders");
        fileFolders.HasKey(x => x.FolderId);
        fileFolders.Property(x => x.Name).HasMaxLength(128).IsRequired();
        fileFolders.Property(x => x.NormalizedName).HasMaxLength(128).IsRequired();
        fileFolders.Property(x => x.ParentScopeId).IsRequired();
        fileFolders.Property(x => x.CreatedAt).HasConversion(unixMilliseconds).IsRequired();
        fileFolders.Property(x => x.UpdatedAt).HasConversion(unixMilliseconds).IsRequired();
        fileFolders.Property(x => x.Version).IsConcurrencyToken().IsRequired();
        fileFolders.HasIndex(x => new { x.ParentScopeId, x.NormalizedName }).IsUnique();
        fileFolders.HasIndex(x => x.OwnerUserId);
        fileFolders.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        fileFolders.HasOne<FileFolder>().WithMany().HasForeignKey(x => x.ParentFolderId)
            .OnDelete(DeleteBehavior.Restrict);

        var catalogFiles = modelBuilder.Entity<CatalogFile>();
        catalogFiles.ToTable("CatalogFiles");
        catalogFiles.HasKey(x => x.CatalogFileId);
        catalogFiles.Property(x => x.DisplayName).HasMaxLength(255).IsRequired();
        catalogFiles.Property(x => x.PublishedAt).HasConversion(unixMilliseconds).IsRequired();
        catalogFiles.Property(x => x.Version).IsConcurrencyToken().IsRequired();
        catalogFiles.HasIndex(x => new { x.FolderId, x.PublishedAt });
        catalogFiles.HasIndex(x => x.FileId);
        catalogFiles.HasOne<FileObject>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Restrict);
        catalogFiles.HasOne<FileFolder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.SetNull);
        catalogFiles.HasOne<User>().WithMany().HasForeignKey(x => x.PublishedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        var publicationReceipts = modelBuilder.Entity<CatalogPublicationReceipt>();
        publicationReceipts.ToTable("CatalogPublicationReceipts");
        publicationReceipts.HasKey(x => x.RequestId);
        publicationReceipts.Property(x => x.DisplayName).HasMaxLength(255).IsRequired();
        publicationReceipts.Property(x => x.PublishedAt).HasConversion(unixMilliseconds).IsRequired();
        publicationReceipts.HasIndex(x => x.PublishedAt);

        var attachments = modelBuilder.Entity<MessageAttachment>();
        attachments.ToTable("MessageAttachments");
        attachments.HasKey(x => x.AttachmentId);
        attachments.Property(x => x.DisplayName).HasMaxLength(255).IsRequired();
        attachments.Property(x => x.ContentType).HasMaxLength(255).IsRequired();
        attachments.HasIndex(x => new { x.MessageId, x.Position }).IsUnique();
        attachments.HasIndex(x => x.FileId);
        attachments.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Restrict);
        attachments.HasOne<FileObject>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Restrict);

        var storageSettings = modelBuilder.Entity<FileStorageSettings>();
        storageSettings.ToTable("FileStorageSettings", table =>
            table.HasCheckConstraint("CK_FileStorageSettings_Singleton", "`Id` = 1"));
        storageSettings.HasKey(x => x.Id);
        storageSettings.Property(x => x.Id).ValueGeneratedNever();
        storageSettings.Property(x => x.MaximumFileSizeBytes).IsRequired();
        storageSettings.Property(x => x.QuotaBytes).IsRequired();
        storageSettings.Property(x => x.Version).IsConcurrencyToken().IsRequired();
    }
}
