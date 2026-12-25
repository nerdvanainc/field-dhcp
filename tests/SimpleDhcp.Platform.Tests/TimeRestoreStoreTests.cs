namespace SimpleDhcp.Platform.Tests;

public sealed class TimeRestoreStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private string FilePath => _dir.File("restore.json");
    private static SavedAddress Entry => Sample.Saved(AddressMethod.IpCommand, "eth0", null, "192.168.100.1");

    [Fact]
    public void 시간_서비스_표시만으로도_파일이_유효하다()
    {
        var store = new RestoreStore(FilePath);
        Assert.False(store.TimeServiceStopped);
        store.SetTimeServiceStopped(true);
        Assert.True(store.Exists);
        Assert.True(new RestoreStore(FilePath).TimeServiceStopped);
        Assert.Empty(store.Load());
        store.SetTimeServiceStopped(false);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void 항목과_표시는_서로_남긴다()
    {
        var store = new RestoreStore(FilePath);
        store.Save(Entry);
        store.SetTimeServiceStopped(true);
        store.Save(Entry);
        Assert.True(store.TimeServiceStopped);
        store.Delete("eth0");
        Assert.True(File.Exists(FilePath));
        Assert.True(store.TimeServiceStopped);
        store.Save(Entry);
        store.SetTimeServiceStopped(false);
        Assert.False(store.TimeServiceStopped);
        Assert.Single(store.Load());
        Assert.DoesNotContain("timeService", File.ReadAllText(FilePath));
        store.Delete("eth0");
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void 없는_파일에서_표시를_끄면_만들지_않는다()
    {
        new RestoreStore(FilePath).SetTimeServiceStopped(false);
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("""{"version":2,"entries":[],"timeServiceStopped":true}""")]
    [InlineData("""{"version":2,"timeServiceStopped":true}""")]
    public void 항목이_없어도_표시가_있으면_읽는다(string json)
    {
        File.WriteAllText(FilePath, json);
        var store = new RestoreStore(FilePath);
        Assert.Empty(store.Load());
        Assert.True(store.TimeServiceStopped);
    }

    [Theory]
    [InlineData("""{"version":2,"entries":[]}""")]
    [InlineData("""{"version":2,"entries":[],"timeServiceStopped":false}""")]
    [InlineData("""{"version":2,"timeServiceStopped":"w32time"}""")]
    [InlineData("""{"version":2,"timeServiceStopped":1}""")]
    [InlineData("""{"version":2,"timeServiceStopped":true,"timeService":"spooler"}""")]
    [InlineData("""{"version":2,"timeServiceStopped":true,"timeServiceStopped":true}""")]
    [InlineData("""{"version":1,"adapterId":"eth0","adapterName":"eth0","method":"IpCommand","addresses":[],"timeServiceStopped":true}""")]
    public void 잘못된_표시는_거부한다(string json)
    {
        File.WriteAllText(FilePath, json);
        var store = new RestoreStore(FilePath);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Throws<InvalidDataException>(() => store.SetTimeServiceStopped(false));
        Assert.Equal(json, File.ReadAllText(FilePath));
    }
}
