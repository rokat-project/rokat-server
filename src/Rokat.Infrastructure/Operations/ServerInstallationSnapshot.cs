using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Rokat.Infrastructure.Operations;

/// <summary>Collects coarse, non-identifying server characteristics once at setup completion.</summary>
internal static partial class ServerInstallationSnapshot
{
    private const long Gibibyte = 1024L * 1024 * 1024;
    private static readonly Regex ReleaseVersion = new(
        @"^(unknown|[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}(-(alpha|beta|rc|preview)\.[0-9]{1,5})?)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static ServerInstallation Create(string database, string duration)
    {
        var version = typeof(ServerInstallationSnapshot).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        if (version is null || !ReleaseVersion.IsMatch(version)) version = "unknown";
        var platform = OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? "windows-11"
            : OperatingSystem.IsWindowsVersionAtLeast(10) ? "windows-10"
            : OperatingSystem.IsWindows() ? "windows-other" : "other";
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => "other"
        };
        var container = Environment.GetEnvironmentVariable("container");
        var lxc = string.Equals(container, "lxc", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(container, "lxc-libvirt", StringComparison.OrdinalIgnoreCase);
        var docker = File.Exists("/.dockerenv") || !lxc &&
            (string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true",
                StringComparison.OrdinalIgnoreCase) || string.Equals(container, "docker", StringComparison.OrdinalIgnoreCase));
        var cpu = ReadSafely(ReadCpuClass);
        var memory = ReadSafely(ReadMemoryClass);
        return new ServerInstallation(Guid.NewGuid(), version, platform, architecture, "unknown", duration,
            docker ? "docker" : "native", database, cpu, memory);
    }

    internal static string CpuClass(double processors) => processors switch
    {
        <= 0 => "unknown",
        < 2 => "lt2",
        < 4 => "2-3",
        < 8 => "4-7",
        _ => "8plus"
    };

    internal static string MemoryClass(long bytes) => bytes switch
    {
        <= 0 => "unknown",
        < 2 * Gibibyte => "lt2",
        < 4 * Gibibyte => "2-3",
        < 8 * Gibibyte => "4-7",
        _ => "8plus"
    };

    private static string ReadCpuClass()
    {
        double processors = Environment.ProcessorCount;
        return OperatingSystem.IsLinux()
            ? LinuxCpuClass("/sys/fs/cgroup", "/proc/self/cgroup", processors)
            : CpuClass(processors);
    }

    internal static string LinuxCpuClass(string root, string membership, double processors)
    {
        var quotaKnown = false;
        foreach (var directory in CgroupDirectories(root, membership))
        {
            var quotaValue = TryRead(Path.Combine(directory, "cpu.max"));
            var quota = quotaValue?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (quota is { Length: 2 } &&
                double.TryParse(quota[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var period) && period > 0)
            {
                if (quota[0] == "max") quotaKnown = true;
                else if (double.TryParse(quota[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) &&
                         amount > 0)
                {
                    quotaKnown = true;
                    processors = Math.Min(processors, amount / period);
                }
                else return "unknown";
            }
            else if (quotaValue is not null) return "unknown";
            var legacyQuota = TryRead(Path.Combine(directory, "cpu.cfs_quota_us"));
            var legacyPeriod = TryRead(Path.Combine(directory, "cpu.cfs_period_us"));
            if (double.TryParse(legacyQuota, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyAmount) &&
                double.TryParse(legacyPeriod, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyInterval) &&
                legacyAmount is -1 or > 0 && legacyInterval > 0)
            {
                quotaKnown = true;
                if (legacyAmount > 0) processors = Math.Min(processors, legacyAmount / legacyInterval);
            }
            else if (legacyQuota is not null || legacyPeriod is not null) return "unknown";
        }
        return !quotaKnown ? "unknown" : CpuClass(processors);
    }

    private static string ReadMemoryClass()
    {
        if (!OperatingSystem.IsWindows())
            return OperatingSystem.IsLinux()
                ? LinuxMemoryClass("/sys/fs/cgroup", "/proc/self/cgroup", "/proc/meminfo")
                : "unknown";

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) && status.TotalPhysical <= long.MaxValue
            ? MemoryClass((long)status.TotalPhysical) : "unknown";
    }

    internal static string LinuxMemoryClass(string root, string membership, string memoryInfo)
    {
        var limited = false;
        var bytes = long.MaxValue;
        foreach (var directory in CgroupDirectories(root, membership))
        {
            var value = TryRead(Path.Combine(directory, "memory.max"));
            value ??= TryRead(Path.Combine(directory, "memory.limit_in_bytes"));
            switch (value)
            {
                case null:
                    continue;
                case "max":
                    limited = true;
                    break;
            }
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit > 0)
            {
                limited = true;
                bytes = Math.Min(bytes, limit);
            }
            else if (value != "max") return "unknown";
        }
        if (!limited) return "unknown";
        var total = File.ReadLines(memoryInfo).FirstOrDefault(line => line.StartsWith("MemTotal:", StringComparison.Ordinal));
        var parts = total?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts is { Length: >= 2 } && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kib) &&
            kib is > 0 and <= long.MaxValue / 1024)
            bytes = Math.Min(bytes, kib * 1024);
        return bytes == long.MaxValue ? "unknown" : MemoryClass(bytes);
    }

    private static IEnumerable<string> CgroupDirectories(string root, string membership)
    {
        root = Path.GetFullPath(root);
        foreach (var entry in File.ReadLines(membership))
        {
            var parts = entry.Split(':', 3);
            if (parts.Length != 3) continue;
            var relative = parts[2].TrimStart('/');
            if (relative.Split('/').Any(part => part == "..")) continue;
            var mount = parts[0] == "0" && parts[1].Length == 0 ? root
                : parts[1].Split(',').Contains("memory") ? Path.Combine(root, "memory")
                : parts[1].Split(',').Contains("cpu") ? Directory.Exists(Path.Combine(root, "cpu"))
                    ? Path.Combine(root, "cpu") : Path.Combine(root, "cpu,cpuacct")
                : null;
            if (mount is null) continue;
            var path = Path.GetFullPath(Path.Combine(mount, relative));
            while (path == mount || path.StartsWith(mount + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                yield return path;
                if (path == mount) break;
                path = Path.GetDirectoryName(path)!;
            }
        }
    }

    private static string? TryRead(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

    private static string ReadSafely(Func<string> read)
    {
        try { return read(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           FormatException or OverflowException or DllNotFoundException or
                                           EntryPointNotFoundException)
        {
            return "unknown";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
