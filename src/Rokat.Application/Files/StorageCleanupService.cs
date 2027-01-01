using Rokat.Application.Security;

namespace Rokat.Application.Files;

public sealed record StorageCleanupPlan(
    IReadOnlyList<Guid> FileIds,
    IReadOnlyList<string> PreviewKeys,
    IReadOnlyList<string> ProfileKeys);

/// <summary>Commits authorized category cleanup before releasing its unreferenced physical assets.</summary>
public interface IStorageCleanupStore
{
    Task<StorageCleanupPlan> PrepareAsync(AdministrationPrincipal actor, string category, CancellationToken ct);
    void DeleteProfileMedia(string key);
}

/// <summary>Releases category assets after their references are durably removed, preserving files used elsewhere.</summary>
public sealed class StorageCleanupService(
    IStorageCleanupStore store,
    FileCatalogService files,
    IFilePreviewStore previews)
{
    public async Task ClearAsync(AdministrationPrincipal actor, string category, CancellationToken ct = default)
    {
        using var previewLease = await FilePreviewGate.EnterAsync(ct);
        var plan = await store.PrepareAsync(actor, category, ct);
        foreach (var id in plan.FileIds) await files.DeleteUnreferencedAsync(id, ct);
        foreach (var key in plan.PreviewKeys) await previews.DeleteAsync(key, ct);
        foreach (var key in plan.ProfileKeys)
        {
            ct.ThrowIfCancellationRequested();
            store.DeleteProfileMedia(key);
        }
    }
}
