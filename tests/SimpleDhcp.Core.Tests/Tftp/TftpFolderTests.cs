using System.Diagnostics;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Core.Tests.Tftp;

public sealed class TftpFolderTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private TftpFolder Folder => new(_temp.Root);

    public void Dispose() => _temp.Dispose();

    private string ReadCode(string name) => Assert.Throws<TftpFileException>(() => Folder.OpenRead(name).Dispose()).Code;
    private string WriteCode(string name) => Assert.Throws<TftpFileException>(() => Folder.CreateUpload(name).Dispose()).Code;

    private byte[] Read(string name)
    {
        using var stream = Folder.OpenRead(name);
        var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    [Theory]
    [InlineData("fw.bin")]
    [InlineData("/fw.bin")]
    [InlineData("\\fw.bin")]
    public void 폴더_안의_파일을_읽는다(string name)
    {
        _temp.Write("fw.bin", [1, 2, 3]);
        Assert.Equal(new byte[] { 1, 2, 3 }, Read(name));
    }

    [Theory]
    [InlineData("a/b/fw.bin")]
    [InlineData("/a\\b/fw.bin")]
    [InlineData("a//b/fw.bin")]
    public void 하위_폴더와_두_구분자를_받는다(string name)
    {
        _temp.Write("a/b/fw.bin", [4]);
        Assert.Equal(new byte[] { 4 }, Read(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("..")]
    [InlineData("../secret")]
    [InlineData("a/../../secret")]
    [InlineData("a\\..\\..\\secret")]
    [InlineData("a/..")]
    [InlineData(".")]
    [InlineData("./a")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("C:fw.bin")]
    [InlineData("fw.bin:stream")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("//server/share/x")]
    [InlineData("\\\\?\\C:\\x")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("a\u007fb")]
    [InlineData("a\uFFFDb")]
    [InlineData("a*")]
    [InlineData("a?")]
    [InlineData("a|b")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("a/NUL.txt")]
    [InlineData("COM1")]
    [InlineData("lpt9.bin")]
    [InlineData("AUX .x")]
    [InlineData("CONIN$")]
    [InlineData("prn/x")]
    [InlineData("fw.bin.")]
    [InlineData("fw.bin ")]
    [InlineData("a./fw.bin")]
    [InlineData("a /fw.bin")]
    [InlineData("fw.bin/")]
    public void 위험한_이름은_읽기와_받기_모두_거부한다(string name)
    {
        Assert.Equal("file-name", ReadCode(name));
        Assert.Equal("file-name", WriteCode(name));
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public void 너무_긴_이름은_거부한다()
    {
        Assert.Equal("file-name", ReadCode(new string('a', 600)));
        Assert.Equal("file-name", ReadCode(new string('a', 300)));
    }

    [Fact]
    public void 없는_파일과_폴더()
    {
        Directory.CreateDirectory(Path.Combine(_temp.Root, "dir"));
        Assert.Equal("not-found", ReadCode("none"));
        Assert.Equal("not-found", ReadCode("none/x"));
        Assert.Equal("not-a-file", ReadCode("dir"));
        _temp.Write("file", []);
        Assert.Equal("not-found", ReadCode("file/x"));
    }

    [Fact]
    public void 공유_폴더가_없으면_찾을_수_없다()
        => Assert.Equal("not-found", Assert.Throws<TftpFileException>(
            () => new TftpFolder(Path.Combine(_temp.Root, "gone")).OpenRead("a")).Code);

    [Fact]
    public void 읽는_동안_다른_읽기는_허용한다()
    {
        var path = _temp.Write("fw.bin", [1]);
        using var first = Folder.OpenRead("fw.bin");
        using var second = Folder.OpenRead("fw.bin");
        Assert.Equal([(byte)1], File.ReadAllBytes(path));
        if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.OpenWrite(path));
    }

    [Fact]
    public void 상한보다_큰_파일은_읽지_않는다()
    {
        Assert.Equal(512L * 1024 * 1024, TftpFolder.DefaultMaxFileSize);
        _temp.Write("big", new byte[11]);
        _temp.Write("ok", new byte[10]);
        var folder = new TftpFolder(_temp.Root, 10);
        Assert.Equal("too-large", Assert.Throws<TftpFileException>(() => folder.OpenRead("big")).Code);
        folder.OpenRead("ok").Dispose();
    }

    [Fact]
    public void 받기는_완료해야_이름이_생긴다()
    {
        using (var upload = Folder.CreateUpload("backup.cfg"))
        {
            upload.Write([1, 2]);
            var temp = Assert.Single(_temp.Files());
            Assert.NotEqual("backup.cfg", temp);
            upload.Write([3]);
            upload.Commit();
        }
        Assert.Equal(["backup.cfg"], _temp.Files());
        Assert.Equal(new byte[] { 1, 2, 3 }, Read("backup.cfg"));
    }

    [Fact]
    public void 완료하지_않으면_임시_파일을_지운다()
    {
        using (var upload = Folder.CreateUpload("x")) upload.Write([1]);
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public void 있는_파일은_받지_않고_덮어쓰지_않는다()
    {
        _temp.Write("x", [7]);
        Assert.Equal("exists", WriteCode("x"));

        using (var upload = Folder.CreateUpload("y"))
        {
            upload.Write([1]);
            _temp.Write("y", [9]);
            Assert.Equal("exists", Assert.Throws<TftpFileException>(upload.Commit).Code);
        }
        Assert.Equal(["x", "y"], _temp.Files());
        Assert.Equal(new byte[] { 9 }, Read("y"));
    }

    [Fact]
    public void 하위_폴더를_만들지_않는다()
    {
        Assert.Equal("not-found", WriteCode("new/x"));
        Assert.False(Directory.Exists(Path.Combine(_temp.Root, "new")));
        Directory.CreateDirectory(Path.Combine(_temp.Root, "dir"));
        Assert.Equal("exists", WriteCode("dir"));
        using var upload = Folder.CreateUpload("dir/x");
        upload.Commit();
        Assert.Equal(["dir/x"], _temp.Files());
    }

    [Fact]
    public void 받는_크기의_상한()
    {
        var folder = new TftpFolder(_temp.Root, 4);
        using (var upload = folder.CreateUpload("x"))
        {
            upload.Write([1, 2, 3, 4]);
            Assert.Equal("too-large", Assert.Throws<TftpFileException>(() => upload.Write([5])).Code);
        }
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public void 폴더_밖을_가리키는_폴더_링크는_거부한다()
    {
        File.WriteAllBytes(Path.Combine(_temp.Outside, "secret"), [1]);
        TempFolder.LinkDirectory(Path.Combine(_temp.Root, "out"), _temp.Outside);
        Assert.Equal("file-name", ReadCode("out/secret"));
        Assert.Equal("file-name", WriteCode("out/new"));
        Assert.Equal("file-name", ReadCode("out"));
        Assert.Single(Directory.GetFiles(_temp.Outside));
    }

    [Fact]
    public void 폴더_안을_가리키는_링크는_따른다()
    {
        _temp.Write("real/fw.bin", [5]);
        TempFolder.LinkDirectory(Path.Combine(_temp.Root, "alias"), Path.Combine(_temp.Root, "real"));
        Assert.Equal(new byte[] { 5 }, Read("alias/fw.bin"));
    }

    [Fact]
    public void 링크_속의_링크도_끝까지_따라가_검사한다()
    {
        File.WriteAllBytes(Path.Combine(_temp.Outside, "secret"), [1]);
        Directory.CreateDirectory(Path.Combine(_temp.Root, "a"));
        TempFolder.LinkDirectory(Path.Combine(_temp.Root, "a", "out"), _temp.Outside);
        // 대상 경로 자체는 폴더 안이지만 중간에 밖으로 나가는 링크가 있다
        TempFolder.LinkDirectory(Path.Combine(_temp.Root, "b"), Path.Combine(_temp.Root, "a", "out"));
        Assert.Equal("file-name", ReadCode("b/secret"));
    }

    [Fact]
    public void 공유_폴더_자체가_링크여도_된다()
    {
        _temp.Write("fw.bin", [3]);
        var link = Path.Combine(_temp.Outside, "share");
        TempFolder.LinkDirectory(link, _temp.Root);
        using (var stream = new TftpFolder(link).OpenRead("fw.bin")) Assert.Equal(3, stream.ReadByte());
        Directory.Delete(link);
    }

    [Fact]
    public void 폴더_밖을_가리키는_파일_링크는_거부한다()
    {
        var secret = Path.Combine(_temp.Outside, "secret");
        File.WriteAllBytes(secret, [1]);
        TempFolder.LinkFile(Path.Combine(_temp.Root, "leak"), secret);
        TempFolder.LinkFile(Path.Combine(_temp.Root, "dangling"), Path.Combine(_temp.Outside, "none"));
        Assert.Equal("file-name", ReadCode("leak"));
        Assert.Equal("file-name", ReadCode("dangling"));
        Assert.Equal("exists", WriteCode("leak"));
        Assert.Equal("exists", WriteCode("dangling"));
        Assert.False(File.Exists(Path.Combine(_temp.Outside, "none")));
    }

    [Fact]
    public async Task 특수_파일은_거부한다()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("FIFO is Unix only");
        var fifo = Path.Combine(_temp.Root, "pipe");
        using (var make = Process.Start("mkfifo", [fifo])) await make.WaitForExitAsync();
        // 그냥 열면 쓰는 쪽이 나타날 때까지 멈춘다
        var code = await Task.Run(() => ReadCode("pipe")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("not-a-file", code);
    }
}
