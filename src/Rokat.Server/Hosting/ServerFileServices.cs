using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Infrastructure.Files;
using Rokat.Server.Configuration;
using Rokat.Server.Files;

namespace Rokat.Server.Hosting;

/// <summary>Registers file storage, preview generation and background cleanup.</summary>
internal static class ServerFileServices
{
    internal static void AddRokatFiles(this IServiceCollection services, RokatOptions settings)
    {
        services.AddScoped<FileFolderService>();
        services.AddScoped<IFileFolderStore, EfFileFolderStore>();
        services.AddScoped<IFileUploadStore, EfFileUploadStore>();
        services.AddScoped<IFileUploadTransportCleaner, TusFileUploadTransportCleaner>();
        services.AddScoped<DiskSpaceAdmission>();
        services.AddScoped<IFileUploadAdmission>(provider => provider.GetRequiredService<DiskSpaceAdmission>());
        services.AddSingleton(provider => new HttpRequestTemporaryFiles(
            Path.Combine(Path.GetFullPath(settings.DataDirectory), "http-temp"),
            provider.GetRequiredService<TimeProvider>()));
        services.AddScoped(provider => new FileUploadService(
            provider.GetRequiredService<ChannelAuthorizationService>(),
            provider.GetRequiredService<IFileUploadStore>(), provider.GetRequiredService<IFileBlobStore>(),
            provider.GetRequiredService<IFileUploadTransportCleaner>(), provider.GetRequiredService<TimeProvider>(),
            TimeSpan.FromHours(settings.Files.UnfinishedUploadHours),
            provider.GetRequiredService<IUnreferencedFileStore>(),
            provider.GetRequiredService<IFileUploadAdmission>()));
        services.AddScoped<FileCatalogService>();
        services.AddScoped<StorageCleanupService>();
        services.AddScoped<IStorageCleanupStore, EfStorageCleanupStore>();
        services.AddScoped<IFileCatalogStore, EfFileCatalogStore>();
        services.AddScoped<IUnreferencedFileStore, EfUnreferencedFileStore>();
        services.AddSingleton<IFileBlobStore>(_ => new LocalFileBlobStore(
            settings.Files.RootDirectory, settings.Files.MaximumFileSizeBytes, settings.Files.QuotaBytes));
        services.AddSingleton<IFileContentReader, FileContentReader>();
        services.AddSingleton<IFilePreviewGenerator>(_ => new FfmpegFilePreviewGenerator(
            settings.Files.FfmpegPath, settings.Files.FfprobePath));
        services.AddSingleton<IFilePreviewStore>(_ => new LocalFilePreviewStore(
            settings.Files.RootDirectory, settings.Files.PreviewBudgetBytes));
        services.AddHostedService<FileUploadCleanupWorker>();
        services.AddHostedService<ServerTemporaryFileCleanupWorker>();
        services.AddScoped<OrphanFileObjectReconciler>();
        services.AddHostedService<OriginalFileOrphanCleanupWorker>();
        services.AddHostedService<DiskSpaceMonitorWorker>();
        services.AddHostedService<FilePreviewWorker>();
    }
}
