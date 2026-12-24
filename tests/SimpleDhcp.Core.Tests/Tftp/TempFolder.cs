using System.Diagnostics;

namespace SimpleDhcp.Core.Tests.Tftp;

/// <summary>시험마다 새로 만드는 임시 폴더. 안에 공유 폴더(root)와 바깥 폴더(outside)를 둔다.</summary>
internal sealed class TempFolder : IDisposable
{
    private readonly string _base = Directory.CreateTempSubdirectory("sdhcp-tftp-").FullName;

    public TempFolder()
    {
        Root = Directory.CreateDirectory(Path.Combine(_base, "root")).FullName;
        Outside = Directory.CreateDirectory(Path.Combine(_base, "outside")).FullName;
    }

    public string Root { get; }
    public string Outside { get; }

    public string Write(string name, byte[] data)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>root 안의 모든 파일. 임시 파일이 남았는지 볼 때 쓴다.</summary>
    public string[] Files() => Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/')).Order().ToArray();

    /// <summary>폴더 링크. Windows에서는 관리자 권한이 필요 없는 정션을 쓴다.</summary>
    public static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var start = new ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public static void LinkFile(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("file symlink needs developer mode on Windows");
        }
    }

    public void Dispose()
    {
        try
        {
            // 링크는 대상까지 지우지 않게 먼저 끊는다
            foreach (var entry in new DirectoryInfo(Root).GetFileSystemInfos("*", new EnumerationOptions
                     { RecurseSubdirectories = true, AttributesToSkip = 0 }).Where(e => e.LinkTarget != null).ToList())
                entry.Delete();
            Directory.Delete(_base, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
