namespace Rokat.Infrastructure.Files;

/// <summary>Walks store-owned temporary names in bounded batches without following symbolic links.</summary>
public sealed class TemporaryFileCleanup(string directory, string pattern, Func<string, bool> ownsName) : IDisposable
{
    private IEnumerator<FileInfo>? _entries;

    public int DeleteOld(DateTimeOffset cutoff, Func<string, bool> canDelete)
    {
        if (!Directory.Exists(directory) || FileStorageIo.IsReparsePoint(directory)) return 0;
        var removed = 0;
        _entries ??= new DirectoryInfo(directory).EnumerateFiles(pattern, SearchOption.TopDirectoryOnly)
            .GetEnumerator();
        for (var scanned = 0; scanned < 500; scanned++)
        {
            bool hasNext;
            try
            {
                hasNext = _entries.MoveNext();
            }
            catch
            {
                Interlocked.Exchange(ref _entries, null)?.Dispose();
                throw;
            }

            if (!hasNext)
            {
                _entries.Dispose();
                _entries = null;
                break;
            }

            var file = _entries.Current;
            try
            {
                if (!ownsName(file.Name) || !canDelete(file.Name) ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc >= cutoff.UtcDateTime)
                    continue;
                file.Delete();
                removed++;
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }

        return removed;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _entries, null)?.Dispose();
    }
}
