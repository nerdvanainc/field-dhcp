namespace SimpleDhcp.Core.Tftp;

/// <summary>내보내면 안 되는 폴더.</summary>
/// <param name="Closed">그 폴더와 그 안을 모두 거부한다.</param>
/// <param name="Whole">그 폴더와 그것을 품은 폴더를 거부한다. 그 안의 하위 폴더는 쓸 수 있다.</param>
public sealed record TftpRootPolicy(IReadOnlyList<string> Closed, IReadOnlyList<string> Whole)
{
    public static TftpRootPolicy ForThisOS()
    {
        static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var home = Folder(Environment.SpecialFolder.UserProfile);
        List<string> closed = [], whole = [home, Folder(Environment.SpecialFolder.ApplicationData),
            Folder(Environment.SpecialFolder.LocalApplicationData)];
        if (home.Length > 0) closed.Add(Path.Combine(home, ".ssh"));
        if (OperatingSystem.IsWindows())
        {
            closed.AddRange([Folder(Environment.SpecialFolder.Windows), Folder(Environment.SpecialFolder.ProgramFiles),
                Folder(Environment.SpecialFolder.ProgramFilesX86)]);
            whole.Add(Folder(Environment.SpecialFolder.CommonApplicationData));
        }
        else
        {
            closed.AddRange(["/bin", "/boot", "/dev", "/etc", "/lib", "/proc", "/root", "/sbin", "/sys", "/usr",
                "/var/lib/simple-dhcp"]);
        }
        return new(closed.Where(p => p.Length > 0).ToList(), whole.Where(p => p.Length > 0).ToList());
    }
}

/// <summary>
/// 사용자가 고른 폴더를 TFTP로 내보내도 되는지. 폴더 안의 파일은 연결된 장비가 모두 읽을 수 있으므로
/// 넓거나 중요한 폴더는 받지 않는다. 폴더를 만들거나 바꾸지 않는다.
/// </summary>
public static class TftpRootRules
{
    /// <summary>
    /// 쓸 수 있으면 null. 아니면 "empty", "relative", "network", "drive-root", "system", "missing", "unreadable".
    /// </summary>
    public static string? Check(string? path, TftpRootPolicy? policy = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "empty";
        // 네트워크와 장치 경로는 파일 시스템을 건드리기 전에 모양으로 거른다
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return "network";
        if (path.Contains('\0')) return "missing";
        try
        {
            if (!Path.IsPathFullyQualified(path)) return "relative";
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.GetPathRoot(full)!;
            if (full.Length <= root.Length) return "drive-root";
            if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network) return "network";
            if (!Directory.Exists(full)) return "missing";
            // 폴더 자체가 링크면 가리키는 곳도 같은 규칙을 지켜야 한다
            var target = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } link
                ? Path.TrimEndingDirectorySeparator(link.FullName) : full;
            if (target != full)
            {
                if (target.StartsWith(@"\\", StringComparison.Ordinal)) return "network";
                if (target.Length <= Path.GetPathRoot(target)!.Length) return "drive-root";
            }
            policy ??= TftpRootPolicy.ForThisOS();
            foreach (var folder in new[] { full, target })
                if (policy.Closed.Any(p => Inside(folder, p)) || policy.Whole.Any(p => Inside(p, folder))) return "system";
            using var entries = Directory.EnumerateFileSystemEntries(full).GetEnumerator();
            entries.MoveNext();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "unreadable";
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
        {
            return "unreadable";
        }
    }

    /// <summary>path가 folder 자체이거나 그 안이다.</summary>
    private static bool Inside(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        folder = Path.TrimEndingDirectorySeparator(folder);
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return path.Equals(folder, comparison) || path.StartsWith(prefix, comparison);
    }
}
