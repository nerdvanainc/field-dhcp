using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Storage;

public sealed class TimeServerStorageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sdhcp-time").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void 시간_서버_설정이_없는_예전_파일은_꺼짐으로_읽는다()
    {
        var path = Path.Combine(_folder, "data.json");
        File.WriteAllText(path, """{"Version":1,"Settings":{"Language":"ko"}}""");
        var store = new JsonStore(path);
        Assert.False(store.Load().Settings.TimeServer);
        Assert.False(store.LastLoadRecovered);
    }

    [Fact]
    public void 시간_서버_설정을_저장하고_다시_읽는다()
    {
        var path = Path.Combine(_folder, "data.json");
        var data = new AppData();
        Assert.False(data.Settings.TimeServer);
        data.Settings.TimeServer = true;
        new JsonStore(path).Save(data);
        Assert.True(new JsonStore(path).Load().Settings.TimeServer);
    }
}
