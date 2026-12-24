using System.Globalization;

namespace SimpleDhcp.Platform;

/// <summary>/proc/net/udp의 inode를 /proc/*/fd에서 찾는다. 다른 사용자의 프로세스는 root만 볼 수 있다.</summary>
internal sealed class LinuxPortOwner(string proc, Func<string, string?> readLink) : IPortOwner
{
    public string? Describe(int udpPort)
    {
        var sockets = new HashSet<string>();
        foreach (var table in new[] { "udp", "udp6" })
        {
            foreach (var line in ReadLines(Path.Combine(proc, "net", table)))
            {
                var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 10) continue;
                var colon = f[1].LastIndexOf(':');
                if (colon >= 0 && int.TryParse(f[1].AsSpan(colon + 1), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out var port) && port == udpPort)
                    sockets.Add($"socket:[{f[9]}]");
            }
        }
        if (sockets.Count == 0) return null;

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(proc))
            {
                if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
                if (!Owns(directory, sockets)) continue;
                var name = ReadLines(Path.Combine(directory, "comm")).FirstOrDefault()?.Trim();
                return $"{(string.IsNullOrEmpty(name) ? "unknown" : name)} (PID {pid})";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return "unknown process";
    }

    private bool Owns(string directory, HashSet<string> sockets)
    {
        try
        {
            foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(directory, "fd")))
                if (readLink(fd) is { } target && sockets.Contains(target)) return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 끝난 프로세스나 볼 수 없는 프로세스
        }
        return false;
    }

    private static string[] ReadLines(string path)
    {
        try
        {
            return File.ReadAllLines(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
