using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Reconciles profile media sizes at startup and for bounded filesystem changes without scanning every admin page.</summary>
public sealed class ProfileMediaSizeIndex : IDisposable
{
    private const int BatchSize = 200;
    private const int MaximumPendingKeys = 1_024;
    private readonly AvatarFileStorage _files;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ProfileMediaSizeIndex>? _logger;
    private readonly FileSystemWatcher _watcher;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _pendingGate = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private bool _fullRefreshPending = true;
    private bool _watcherRebuildPending;
    private int _disposed;

    public ProfileMediaSizeIndex(AvatarFileStorage files, IServiceScopeFactory scopes,
        ILogger<ProfileMediaSizeIndex>? logger = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _logger = logger;
        _watcher = new FileSystemWatcher(files.RootPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite |
                           NotifyFilters.Attributes
        };
        _watcher.Created += FileChanged;
        _watcher.Changed += FileChanged;
        _watcher.Deleted += FileChanged;
        _watcher.Renamed += FileRenamed;
        _watcher.Error += WatcherFailed;
        // Begin observing before the first scan so mutations during initialization are replayed afterwards.
        _watcher.EnableRaisingEvents = true;
    }

    public async Task RefreshPendingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool all;
            string[] keys;
            lock (_pendingGate)
            {
                all = _fullRefreshPending;
                _fullRefreshPending = false;
                keys = [.. _pending];
                _pending.Clear();
            }

            if (!all && keys.Length == 0) return;
            try
            {
                if (all)
                {
                    await RefreshAllCoreAsync(cancellationToken).ConfigureAwait(false);
                    // Replay at most one bounded batch observed during startup/recovery.
                    // A continuing change stream or another overflow belongs to the next request.
                    lock (_pendingGate)
                    {
                        if (_fullRefreshPending) return;
                        keys = [.. _pending];
                        _pending.Clear();
                    }
                }

                if (keys.Length > 0) await RefreshKeysCoreAsync(keys, cancellationToken).ConfigureAwait(false);
                if (all) ReportWatcherRebuildComplete();
            }
            catch
            {
                RequestFullRefresh();
                throw;
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>Checks only displayed profile keys and reports whether SQL paging must be repeated with current sizes.</summary>
    public async Task<bool> RefreshKeysAsync(IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (keys.Count == 0) return false;
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshKeysCoreAsync(keys, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<bool> RefreshKeysCoreAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        var changed = false;
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = _files.GetSize(key);
            changed |= await database.Users.Where(user => user.AvatarStorageKey == key && user.AvatarSize != size)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.AvatarSize, size), cancellationToken)
                .ConfigureAwait(false) > 0;
            changed |= await database.Users.Where(user => user.BannerStorageKey == key && user.BannerSize != size)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.BannerSize, size), cancellationToken)
                .ConfigureAwait(false) > 0;
        }

        return changed;
    }

    private async Task RefreshAllCoreAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        Guid? after = null;
        while (true)
        {
            var query = database.Users.AsNoTracking();
            if (after is { } boundary) query = query.Where(user => user.Id.CompareTo(boundary) > 0);
            var page = await query.OrderBy(user => user.Id).Select(user => new
            { user.Id, user.AvatarStorageKey, user.AvatarSize, user.BannerStorageKey, user.BannerSize })
                .Take(BatchSize).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            if (page.Length == 0) return;
            foreach (var user in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var avatarSize = _files.GetSize(user.AvatarStorageKey);
                if (avatarSize != user.AvatarSize)
                    await database.Users.Where(current =>
                            current.Id == user.Id && current.AvatarStorageKey == user.AvatarStorageKey &&
                            current.AvatarSize != avatarSize)
                        .ExecuteUpdateAsync(update => update.SetProperty(current => current.AvatarSize, avatarSize),
                            cancellationToken).ConfigureAwait(false);
                var bannerSize = _files.GetSize(user.BannerStorageKey);
                if (bannerSize != user.BannerSize)
                    await database.Users.Where(current =>
                            current.Id == user.Id && current.BannerStorageKey == user.BannerStorageKey &&
                            current.BannerSize != bannerSize)
                        .ExecuteUpdateAsync(update => update.SetProperty(current => current.BannerSize, bannerSize),
                            cancellationToken).ConfigureAwait(false);
            }

            after = page[^1].Id;
        }
    }

    private void FileChanged(object sender, FileSystemEventArgs args)
    {
        Enqueue(args.Name);
    }

    private void FileRenamed(object sender, RenamedEventArgs args)
    {
        Enqueue(args.OldName);
        Enqueue(args.Name);
    }

    private void WatcherFailed(object sender, ErrorEventArgs args)
    {
        var error = args.GetException();
        RequestFullRefresh(error is InternalBufferOverflowException ? "WatcherBufferOverflow" : "WatcherFailed", error);
    }

    private void Enqueue(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || Path.GetFileName(key) != key ||
            key.EndsWith(".upload", StringComparison.OrdinalIgnoreCase)) return;
        lock (_pendingGate)
        {
            if (_disposed != 0 || _fullRefreshPending) return;
            if (_pending.Count >= MaximumPendingKeys)
            {
                _pending.Clear();
                _fullRefreshPending = true;
                ReportWatcherRebuildPending("PendingChangesLimitExceeded");
            }
            else
            {
                _pending.Add(key);
            }
        }
    }

    private void RequestFullRefresh(string? watcherFailure = null, Exception? error = null)
    {
        lock (_pendingGate)
        {
            if (_disposed != 0) return;
            _pending.Clear();
            _fullRefreshPending = true;
            if (watcherFailure is not null) ReportWatcherRebuildPending(watcherFailure, error);
        }
    }

    private void ReportWatcherRebuildPending(string failureCode, Exception? error = null)
    {
        if (_watcherRebuildPending) return;
        _watcherRebuildPending = true;
        _logger?.LogWarning(
            "Profile media size index requires a full rebuild. Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType}",
            "ProfileMediaSizeIndex", failureCode, error?.GetType().Name);
    }

    private void ReportWatcherRebuildComplete()
    {
        lock (_pendingGate)
        {
            if (_disposed != 0 || _fullRefreshPending || !_watcherRebuildPending) return;
            _watcherRebuildPending = false;
            if (_logger?.IsEnabled(LogLevel.Information) == true)
                _logger.LogInformation("Profile media size index rebuilt. Operation={Operation}", "ProfileMediaSizeIndex");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watcher.Dispose();
        lock (_pendingGate)
        {
            _pending.Clear();
        }

        // Host shutdown drains requests before disposing the singleton and its synchronization owner.
        _refreshGate.Dispose();
    }
}
