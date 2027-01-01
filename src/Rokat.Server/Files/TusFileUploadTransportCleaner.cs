using Rokat.Application.Files;
using Rokat.Server.Configuration;
using tusdotnet.Stores;

namespace Rokat.Server.Files;

/// <summary>Deletes staged Tus resources after the application has committed cancellation of their upload intent.</summary>
internal sealed class TusFileUploadTransportCleaner(FileStorageOptions options) : IFileUploadTransportCleaner
{
    public async Task DeleteAsync(string transportId, CancellationToken ct)
    {
        var store = new TusDiskStore(Path.Combine(options.RootDirectory, "uploads"));
        if (await store.FileExistAsync(transportId, ct)) await store.DeleteFileAsync(transportId, ct);
    }
}
