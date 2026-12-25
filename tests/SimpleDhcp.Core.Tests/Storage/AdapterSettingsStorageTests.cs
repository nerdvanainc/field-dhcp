using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Storage;

public sealed class AdapterSettingsStorageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sdhcp-adapters").FullName;
    private string FilePath => Path.Combine(_folder, "data.json");

    public void Dispose() => Directory.Delete(_folder, true);

    private AppData Load(string json)
    {
        File.WriteAllText(FilePath, json);
        var store = new JsonStore(FilePath);
        var data = store.Load();
        Assert.False(store.LastLoadRecovered);
        return data;
    }

    [Fact]
    public void 예전_설정은_어댑터별_설정으로_옮긴다()
    {
        var s = Load("""
            {"Settings":{"AdapterId":"eth-old","ServerAddress":"192.0.2.1","PrefixLength":25,"PoolFirst":"192.0.2.10","PoolLast":"192.0.2.20"}}
            """).Settings;
        Assert.Equal(["eth-old"], s.SelectedAdapters);
        var a = Assert.Single(s.Adapters);
        Assert.Equal(("eth-old", "192.0.2.1", 25, "192.0.2.10", "192.0.2.20"),
            (a.Id, a.Address, a.PrefixLength, a.PoolFirst, a.PoolLast));
    }

    [Fact]
    public void 이미_어댑터별_설정이_있으면_예전_값으로_덮지_않는다()
    {
        var s = Load("""
            {"Settings":{"AdapterId":"a","ServerAddress":"192.0.2.1","SelectedAdapters":["b","c"],
              "Adapters":[{"Id":"b","Address":"198.51.100.1","PrefixLength":24}]}}
            """).Settings;
        Assert.Equal(["b", "c"], s.SelectedAdapters);
        Assert.Equal("b", Assert.Single(s.Adapters).Id);
    }

    [Fact]
    public void 저장하고_다시_읽는다()
    {
        var data = new AppData();
        data.Settings.SelectedAdapters = ["a", "usb"];
        data.Settings.Upsert(new AdapterSettings { Id = "a", Address = "192.0.2.1", PrefixLength = 24 });
        data.Settings.Upsert(new AdapterSettings { Id = "usb", PoolFirst = "198.51.100.10", PoolLast = "198.51.100.20" });
        Assert.True(new JsonStore(FilePath).Save(data.Clone()));
        var s = new JsonStore(FilePath).Load().Settings;
        Assert.Equal(["a", "usb"], s.SelectedAdapters);
        Assert.Equal(["a", "usb"], s.Adapters.Select(x => x.Id));
        Assert.Equal("198.51.100.10", s.Find("usb")!.PoolFirst);
        Assert.Equal("", s.Find("usb")!.Address);
    }

    [Fact]
    public void 손으로_고친_잘못된_값은_버린다()
    {
        var longId = new string('x', 257);
        var s = Load($$$"""
            {"Settings":{"SelectedAdapters":["a",null,"","a","b\u0001","{{{longId}}}"],
              "Adapters":[null,{"Id":null},{"Id":""},{"Id":"{{{longId}}}"},
                {"Id":"a","Address":"999.1.1.1","PrefixLength":99,"PoolFirst":"1","PoolLast":null},
                {"Id":"a","Address":"192.0.2.1"}]}}
            """).Settings;
        Assert.Equal(["a"], s.SelectedAdapters);
        var a = Assert.Single(s.Adapters);
        Assert.Equal(("", 24, "", ""), (a.Address, a.PrefixLength, a.PoolFirst, a.PoolLast));
    }

    [Fact]
    public void null_목록은_빈_목록이다()
    {
        var s = Load("""{"Settings":{"SelectedAdapters":null,"Adapters":null}}""").Settings;
        Assert.Empty(s.SelectedAdapters);
        Assert.Empty(s.Adapters);
    }

    [Fact]
    public void 개수_상한을_넘으면_뒤의_것을_남긴다()
    {
        var items = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"Id":"a{{i}}"}"""));
        var ids = string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"a{i}\""));
        var s = Load("{\"Settings\":{\"SelectedAdapters\":[" + ids + "],\"Adapters\":[" + items + "]}}").Settings;
        Assert.Equal(AppSettings.MaxAdapters, s.Adapters.Count);
        Assert.Equal("a99", s.Adapters[^1].Id);
        Assert.Equal(AppSettings.MaxAdapters, s.SelectedAdapters.Count);

        s.Upsert(new AdapterSettings { Id = "new" });
        Assert.Equal(AppSettings.MaxAdapters, s.Adapters.Count);
        Assert.Equal("new", s.Adapters[^1].Id);
    }
}
