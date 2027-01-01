namespace Rokat.Infrastructure.Files;

public sealed record StorageVolumeCapacity(long TotalBytes, long AvailableBytes);
public sealed record StorageVolumeReadResult(StorageVolumeCapacity? Capacity, string? FailureCode);

/// <summary>Reads capacity from the actual volume containing a storage directory, following mounts and Windows junctions.</summary>
public static class StorageVolumeInfo
{
    public static StorageVolumeCapacity? Read(string directory)
        => ReadDetailed(directory).Capacity;

    public static StorageVolumeReadResult ReadDetailed(string directory)
    {
        try
        {
            var path = Path.GetFullPath(directory);
            // Linux statfs follows the directory's actual mount. Windows DriveInfo first normalizes to a drive root.
            if (OperatingSystem.IsWindows()) path = ResolveDirectoryLinks(path);
            var drive = new DriveInfo(path);
            var total = drive.TotalSize;
            var available = drive.AvailableFreeSpace;
            return total > 0 && available >= 0
                ? new StorageVolumeReadResult(new StorageVolumeCapacity(total, Math.Min(total, available)), null)
                : new StorageVolumeReadResult(null, "InvalidCapacity");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              ArgumentException or NotSupportedException
                                              or System.Security.SecurityException)
        {
            return new StorageVolumeReadResult(null, exception switch
            {
                UnauthorizedAccessException or System.Security.SecurityException => "AccessDenied",
                IOException => "IoFailure",
                ArgumentException => "InvalidPath",
                _ => "UnsupportedVolume"
            });
        }
    }

    private static string ResolveDirectoryLinks(string directory)
    {
        var root = Path.GetPathRoot(directory) ??
                   throw new ArgumentException("The storage directory must have a rooted path.", nameof(directory));
        var resolved = root;
        foreach (var part in directory[root.Length..]
                     .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = new DirectoryInfo(Path.Combine(resolved, part));
            resolved = candidate.LinkTarget is null
                ? candidate.FullName
                : candidate.ResolveLinkTarget(true)?.FullName
                  ?? throw new IOException("The storage directory link cannot be resolved.");
        }

        return resolved;
    }
}
