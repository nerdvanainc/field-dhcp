namespace SimpleDhcp.Platform;

/// <summary>실행할 시스템 도구의 절대 경로. PATH를 쓰지 않는다.</summary>
internal static class SystemTools
{
    private static readonly string[] LinuxFolders = ["/usr/sbin", "/usr/bin", "/sbin", "/bin"];

    public static string Netsh => Path.Combine(Environment.SystemDirectory, "netsh.exe");

    public static string? FindLinux(string name)
        => LinuxFolders.Select(folder => $"{folder}/{name}").FirstOrDefault(File.Exists);
}
