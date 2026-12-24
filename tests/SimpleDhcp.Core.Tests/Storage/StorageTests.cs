using System.Net;
using System.Text;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Storage;

public class StorageTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "sdhcp-test-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(dir, "data.json");
    private const string M1 = "02:00:00:00:00:01", M2 = "02:00:00:00:00:02", M3 = "02:00:00:00:00:03";
    private static readonly string[] DefaultSubnets =
    [
        "192.168.0.0/24", "192.168.1.0/24", "192.168.2.0/24", "192.168.10.0/24", "192.168.100.0/24",
        "192.168.219.0/24", "10.0.0.0/24", "10.0.1.0/24", "10.10.10.0/24", "172.16.0.0/24",
    ];

    public StorageTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch (IOException) { } }

    private AppData LoadText(string json)
    {
        File.WriteAllText(FilePath, json, new UTF8Encoding(true));
        var store = new JsonStore(FilePath);
        var data = store.Load();
        Assert.False(store.LastLoadRecovered);
        Assert.False(store.LastLoadFailed);
        return data;
    }

    private static void AssertDefaultSettings(AppSettings s)
    {
        Assert.Equal("auto", s.Language);
        Assert.Equal("", s.AdapterId);
        Assert.Equal("", s.ServerAddress);
        Assert.Equal(24, s.PrefixLength);
        Assert.Equal("", s.PoolFirst);
        Assert.Equal("", s.PoolLast);
        Assert.Equal(60, s.LeaseMinutes);
        Assert.False(s.SendGateway);
        Assert.Empty(s.Dns);
        Assert.Equal("", s.Ports);
        Assert.Equal(64, s.ScanConcurrency);
        Assert.Equal(DefaultSubnets, s.StaticSubnets);
        Assert.Null(s.Left);
        Assert.Null(s.Top);
        Assert.Null(s.Width);
        Assert.Null(s.Height);
    }

    [Fact]
    public void 파일이_없으면_기본값()
    {
        var store = new JsonStore(FilePath);
        var d = store.Load();
        Assert.False(store.FileExisted);
        Assert.Equal(1, d.Version);
        Assert.Empty(d.Aliases);
        Assert.Empty(d.Leases);
        Assert.Empty(d.Reservations);
        AssertDefaultSettings(d.Settings);
    }

    [Fact]
    public void 저장한_값을_그대로_읽는다()
    {
        var t = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(9));
        var lease = new Lease(new MacAddress(0x020000000001), IPAddress.Parse("192.0.2.5"), "board", t, t.AddHours(1));
        var data = new AppData();
        data.Aliases[M1] = "시험 보드";
        data.Leases.Add(LeaseRecord.From(lease));
        data.Reservations[M2] = "192.0.2.9";
        var s = data.Settings;
        (s.Language, s.AdapterId, s.ServerAddress, s.PrefixLength) = ("ko", "eth-test", "192.0.2.1", 25);
        (s.PoolFirst, s.PoolLast, s.LeaseMinutes, s.SendGateway) = ("192.0.2.10", "192.0.2.20", 5, true);
        (s.Dns, s.Ports, s.ScanConcurrency, s.StaticSubnets) = (["192.0.2.53"], "22,80", 8, ["198.51.100.0/24"]);
        (s.Left, s.Top, s.Width, s.Height) = (-10, 20, 800, 600);

        var store = new JsonStore(FilePath);
        Assert.True(store.Save(data));
        Assert.Contains("시험 보드", File.ReadAllText(FilePath, Encoding.UTF8));
        Assert.Equal([FilePath], Directory.GetFiles(dir));

        var back = new JsonStore(FilePath).Load();
        Assert.Equal("시험 보드", back.Aliases[M1]);
        Assert.Equal(lease, Assert.Single(back.Leases).ToLease());
        Assert.Equal("192.0.2.9", back.Reservations[M2]);
        Assert.Equal(IPAddress.Parse("192.0.2.9"), back.ReservationMap()[new MacAddress(0x020000000002)]);
        var b = back.Settings;
        Assert.Equal(("ko", "eth-test", "192.0.2.1", 25), (b.Language, b.AdapterId, b.ServerAddress, b.PrefixLength));
        Assert.Equal(("192.0.2.10", "192.0.2.20", 5, true), (b.PoolFirst, b.PoolLast, b.LeaseMinutes, b.SendGateway));
        Assert.Equal(["192.0.2.53"], b.Dns);
        Assert.Equal(("22,80", 8), (b.Ports, b.ScanConcurrency));
        Assert.Equal(["198.51.100.0/24"], b.StaticSubnets);
        Assert.Equal((-10.0, 20.0, 800.0, 600.0), (b.Left, b.Top, b.Width, b.Height));
    }

    [Fact]
    public void null은_기본값이_된다()
    {
        var d = LoadText("""{"Aliases":null,"Leases":null,"Reservations":null,"Settings":null}""");
        Assert.Empty(d.Aliases);
        Assert.Empty(d.Leases);
        Assert.Empty(d.Reservations);
        AssertDefaultSettings(d.Settings);

        AssertDefaultSettings(LoadText("""
            {"Settings":{"Language":null,"AdapterId":null,"ServerAddress":null,"PoolFirst":null,"PoolLast":null,
             "Dns":null,"Ports":null,"StaticSubnets":null}}
            """).Settings);
    }

    [Theory]
    [InlineData("""{"Language":"jp","PrefixLength":0,"LeaseMinutes":0,"ScanConcurrency":0,"Width":-5,"Height":0,"Left":1e300,"Top":-1e300}""")]
    [InlineData("""{"PrefixLength":31,"LeaseMinutes":10081,"ScanConcurrency":257,"Ports":"abc","StaticSubnets":[]}""")]
    [InlineData("""{"ServerAddress":"1","PoolFirst":"999.0.0.1","PoolLast":"::1","Dns":["x",null],"StaticSubnets":["192.0.2.0/16","bad",null]}""")]
    public void 범위를_벗어난_설정은_기본값(string settings)
        => AssertDefaultSettings(LoadText($$"""{"Settings":{{settings}}}""").Settings);

    [Fact]
    public void 잘못된_항목만_버린다()
    {
        var d = LoadText("""
            {"Version":0,
             "Aliases":{"02-00-00-00-00-01":"a\nb","nonsense":"x","02:00:00:00:00:02":"  ","02:00:00:00:00:03":null},
             "Leases":[null,{"Mac":"bad","Address":"192.0.2.1"},{"Mac":"02:00:00:00:00:02","Address":"999.1.1.1"},
               {"Mac":"ff:ff:ff:ff:ff:ff","Address":"192.0.2.3"},{"Mac":"02:00:00:00:00:03","Address":null},
               {"Mac":"02:00:00:00:00:04","Address":"0.0.0.0"},
               {"Mac":"02-00-00-00-00-01","Address":"192.0.2.2","HostName":" a\u0000b\u202E\n "}],
             "Reservations":{"02-00-00-00-00-01":"192.0.2.9","bad":"192.0.2.8","02:00:00:00:00:02":"x",
               "02:00:00:00:00:03":null,"02:00:00:00:00:04":"192.0.2.9","00:00:00:00:00:00":"192.0.2.7"},
             "Settings":{"Dns":["192.0.2.53","bad","192.0.2.53","192.0.2.54"],
               "StaticSubnets":["198.51.100.77/24","bad","198.51.100.0/24"],"Ports":" 22,80 "}}
            """);
        Assert.Equal(1, d.Version);
        Assert.Equal([M1], d.Aliases.Keys);
        Assert.Equal("a b", d.Aliases[M1]);
        var lease = Assert.Single(d.Leases);
        Assert.Equal((M1, "192.0.2.2", "ab"), (lease.Mac, lease.Address, lease.HostName));
        Assert.Equal([M1], d.Reservations.Keys);
        Assert.Equal(["192.0.2.53", "192.0.2.54"], d.Settings.Dns);
        Assert.Equal(["198.51.100.0/24"], d.Settings.StaticSubnets);
        Assert.Equal("22,80", d.Settings.Ports);
    }

    [Fact]
    public void 같은_장비의_기록은_최근_것만_남긴다()
    {
        var d = LoadText($$"""
            {"Leases":[{"Mac":"{{M1}}","Address":"192.0.2.2","GrantedAt":"2026-01-02T00:00:00Z"},
              {"Mac":"{{M1}}","Address":"192.0.2.3","GrantedAt":"2026-01-01T00:00:00Z"},
              {"Mac":"{{M3}}","Address":"192.0.2.4","HostName":"{{new string('h', 100)}}"}]}
            """);
        Assert.Equal(["192.0.2.2", "192.0.2.4"], d.Leases.Select(l => l.Address));
        Assert.Equal(63, d.Leases[1].HostName!.Length);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{"Settings":{"LeaseMinutes":"abc"}}""")]
    public void 손상된_파일은_보존한다(string content)
    {
        File.WriteAllText(FilePath, content);
        var store = new JsonStore(FilePath);
        Assert.Empty(store.Load().Aliases);
        Assert.True(store.FileExisted);
        Assert.True(store.LastLoadRecovered);
        Assert.False(File.Exists(FilePath));
        Assert.Equal(content, File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*.corrupt-*"))));
    }

    [Fact]
    public void 보존하지_못한_손상_파일은_덮어쓰지_않는다()
    {
        File.WriteAllText(FilePath, "{ not json");
        var store = new JsonStore(FilePath) { PreserveHook = _ => false };
        store.Load();
        Assert.True(store.LastLoadFailed);
        Assert.False(store.Save(new AppData()));
        Assert.Equal("{ not json", File.ReadAllText(FilePath));
    }

    [Fact]
    public void 읽지_못한_파일은_다시_읽기_전까지_덮어쓰지_않는다()
    {
        if (!OperatingSystem.IsWindows()) return; // 공유 잠금으로 읽기 실패를 만드는 방법은 Windows 전용
        var store = new JsonStore(FilePath);
        Assert.True(store.Save(new AppData()));
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.Load();
            Assert.True(store.LastLoadFailed);
        }
        Assert.False(store.Save(new AppData()));
        store.Load();
        Assert.False(store.LastLoadFailed);
        Assert.True(store.Save(new AppData()));
    }

    [Fact]
    public void 저장에_실패하면_false이고_임시_파일이_남지_않는다()
    {
        Directory.CreateDirectory(FilePath);
        Assert.False(new JsonStore(FilePath).Save(new AppData()));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public void 파일을_한_번에_교체한다()
    {
        var temp = Path.Combine(dir, "t");
        var dest = Path.Combine(dir, "d");
        File.WriteAllText(dest, "old");
        File.WriteAllText(temp, "new");
        FileUtil.ReplaceAtomic(temp, dest);
        Assert.Equal("new", File.ReadAllText(dest));
        Assert.ThrowsAny<IOException>(() => FileUtil.ReplaceAtomic(temp, dest));
    }

    [Fact]
    public void 기본_설정의_포트는_기본_목록을_뜻한다()
        => Assert.Equal(KnownPorts.Default, new AppSettings().PortList());

    [Fact]
    public void 설정한_포트_목록()
        => Assert.Equal([22, 80], new AppSettings { Ports = "80,22" }.PortList());
}
