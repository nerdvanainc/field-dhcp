using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Core.Tests.Tftp;

/// <summary>TFTP로 내보낼 폴더를 고를 때의 검사.</summary>
public sealed class TftpRootRulesTests : IDisposable
{
    private readonly TempFolder _temp = new();
    public void Dispose() => _temp.Dispose();

    private string Make(params string[] parts)
    {
        var path = Path.Combine([_temp.Root, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>시험 폴더 안에 흉내 낸 보호 폴더.</summary>
    private TftpRootPolicy Policy() => new([Make("windows")], [Make("users", "me")]);

    [Fact]
    public void 보통_폴더는_쓸_수_있다()
    {
        var policy = Policy();
        Assert.Null(TftpRootRules.Check(Make("tftp"), policy));
        Assert.Null(TftpRootRules.Check(Make("users", "me", "tftp"), policy));
        Assert.Null(TftpRootRules.Check(Make("tftp") + Path.DirectorySeparatorChar, policy));
        // 기본 규칙에서도 임시 폴더 안은 쓸 수 있다
        Assert.Null(TftpRootRules.Check(Make("tftp")));
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   ", "empty")]
    [InlineData("tftp", "relative")]
    [InlineData("..\\tftp", "relative")]
    [InlineData("\\\\server\\share", "network")]
    [InlineData("//server/share", "network")]
    [InlineData("\\\\?\\C:\\tftp", "network")]
    public void 경로_모양으로_거른다(string path, string code) => Assert.Equal(code, TftpRootRules.Check(path, Policy()));

    [Fact]
    public void 드라이브_전체는_거부한다()
        => Assert.Equal("drive-root", TftpRootRules.Check(Path.GetPathRoot(_temp.Root)!, Policy()));

    [Fact]
    public void 없는_폴더와_파일은_거부하고_만들지_않는다()
    {
        var missing = Path.Combine(_temp.Root, "none");
        Assert.Equal("missing", TftpRootRules.Check(missing, Policy()));
        Assert.False(Directory.Exists(missing));
        var file = Path.Combine(_temp.Root, "file");
        File.WriteAllText(file, "x");
        Assert.Equal("missing", TftpRootRules.Check(file, Policy()));
        Assert.Equal("missing", TftpRootRules.Check(_temp.Root + "\0x", Policy()));
    }

    [Fact]
    public void 시스템_폴더와_사용자_폴더_전체는_거부한다()
    {
        var policy = Policy();
        Assert.Equal("system", TftpRootRules.Check(Make("windows"), policy));
        Assert.Equal("system", TftpRootRules.Check(Make("windows", "sub"), policy));
        Assert.Equal("system", TftpRootRules.Check(Make("users", "me"), policy));
        Assert.Equal("system", TftpRootRules.Check(Make("users"), policy));
        // 보호 폴더를 품은 폴더
        Assert.Equal("system", TftpRootRules.Check(_temp.Root, policy));
        // 이름이 앞부분만 같은 폴더는 다른 폴더다
        Assert.Null(TftpRootRules.Check(Make("windows-backup"), policy));
    }

    [Fact]
    public void 기본_규칙은_사용자_폴더_전체를_거부한다()
        => Assert.Equal("system", TftpRootRules.Check(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
}
