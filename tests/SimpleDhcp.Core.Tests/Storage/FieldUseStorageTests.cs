using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Storage;

public sealed class FieldUseStorageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sdhcp-field").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private AppData Load(string json)
    {
        var path = Path.Combine(_folder, "data.json");
        File.WriteAllText(path, json);
        var store = new JsonStore(path);
        var data = store.Load();
        Assert.False(store.LastLoadRecovered);
        return data;
    }

    [Fact]
    public void 예전_저장_파일은_그대로_읽힌다()
    {
        var data = Load("""
            {"Version":1,"Leases":[{"Mac":"02:00:00:00:00:01","Address":"192.0.2.10","GrantedAt":"2026-01-01T00:00:00+00:00","ExpiresAt":"2026-01-01T01:00:00+00:00"}],"Settings":{"Language":"ko"}}
            """);
        Assert.Null(Assert.Single(data.Leases).FirstSeenAt);
        Assert.Equal("", data.Settings.SshUser);
        Assert.Equal("", data.Settings.TerminalProgram);
        Assert.Equal("", data.Settings.TerminalArguments);
    }

    [Fact]
    public void 처음_본_시각과_터미널_설정을_저장하고_다시_읽는다()
    {
        var path = Path.Combine(_folder, "data.json");
        var data = new AppData();
        var seen = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        data.Leases.Add(new LeaseRecord { Mac = "02:00:00:00:00:01", Address = "192.0.2.10", FirstSeenAt = seen });
        data.Settings.SshUser = "pi";
        data.Settings.TerminalProgram = "putty";
        data.Settings.TerminalArguments = "-ssh {user}@{ip} -P {port}";
        Assert.True(new JsonStore(path).Save(data.Clone()));
        var loaded = new JsonStore(path).Load();
        Assert.Equal(seen, loaded.Leases[0].FirstSeenAt);
        Assert.Equal("pi", loaded.Settings.SshUser);
        Assert.Equal("putty", loaded.Settings.TerminalProgram);
        Assert.Equal("-ssh {user}@{ip} -P {port}", loaded.Settings.TerminalArguments);
    }

    [Fact]
    public void 손으로_고친_잘못된_터미널_설정은_버린다()
    {
        var data = Load("""
            {"Settings":{"SshUser":"-oProxyCommand=calc","TerminalProgram":null,"TerminalArguments":"a\u0000b"}}
            """);
        Assert.Equal("", data.Settings.SshUser);
        Assert.Equal("", data.Settings.TerminalProgram);
        Assert.Equal("", data.Settings.TerminalArguments);
    }
}
