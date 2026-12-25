using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Storage;

public class TftpStorageTests
{
    private static AppSettings Load(string settings)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, $$"""{"Version":1,"Settings":{{settings}}}""");
        try { return new JsonStore(path).Load().Settings; }
        finally { File.Delete(path); }
    }

    [Fact]
    public void 옛_파일은_꺼짐이다()
    {
        var s = Load("{}");
        Assert.Equal((false, "", false, ""), (s.Tftp, s.TftpFolder, s.TftpAllowWrite, s.BootFile));
    }

    [Fact]
    public void 저장한_값을_읽는다()
    {
        var s = Load("""{"Tftp":true,"TftpFolder":"/srv/tftp","TftpAllowWrite":true,"BootFile":"pxelinux.0"}""");
        Assert.Equal((true, "/srv/tftp", true, "pxelinux.0"), (s.Tftp, s.TftpFolder, s.TftpAllowWrite, s.BootFile));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"a\\u0001b\"")]
    public void 잘못된_값은_비운다(string json)
    {
        var s = Load($$"""{"TftpFolder":{{json}},"BootFile":{{json}}}""");
        Assert.Equal(("", ""), (s.TftpFolder, s.BootFile));
    }

    [Fact]
    public void 영문이_아닌_부팅_파일_이름은_비운다()
        => Assert.Equal("", Load("""{"BootFile":"부팅.bin"}""").BootFile);
}
