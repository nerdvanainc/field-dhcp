using System.Reflection;
using System.Runtime.InteropServices;

namespace SimpleDhcp.Platform.Tests;

public class DllSearchTests
{
    [Fact]
    public void 네이티브_라이브러리는_System32에서만_찾는다()
        => Assert.Equal(DllImportSearchPath.System32,
            typeof(ServerManager).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths);

    [Fact]
    public void Linux의_libc_호출은_그대로_된다()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var dir = new TempDir();
        UnixFile.SyncDirectory(dir.Path);
        Assert.Throws<FileNotFoundException>(() => UnixFile.OpenReadNoFollow(dir.File("none")));
        File.WriteAllText(dir.File("a"), "x");
        using var stream = UnixFile.OpenReadNoFollow(dir.File("a"));
        Assert.Equal('x', stream.ReadByte());
    }
}
