using System.Security.AccessControl;
using System.Security.Principal;

namespace SimpleDhcp.Platform.Tests;

public sealed class RestoreStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private string FilePath => _dir.File("restore.json");

    [Fact]
    public void 저장하고_읽는다()
    {
        var store = new RestoreStore(_dir.File(Path.Combine("sub", "restore.json")));
        Assert.False(store.Exists);
        Assert.Empty(store.Load());
        foreach (var saved in new[]
        {
            Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1", "192.168.0.250"),
            Sample.Saved(AddressMethod.NetworkManager, "eth0", Sample.Uuid, "192.168.100.1"),
            Sample.Saved(AddressMethod.IpCommand, "enp3s0"),
        })
        {
            store.Save(saved);
            var loaded = store.Load()[^1];
            Assert.Equal((saved.AdapterId, saved.AdapterName, saved.Method, saved.PreviousConnection),
                (loaded.AdapterId, loaded.AdapterName, loaded.Method, loaded.PreviousConnection));
            Assert.Equal(saved.Addresses, loaded.Addresses);
        }
        Assert.Single(Directory.GetFiles(_dir.File("sub")));
        foreach (var entry in store.Load())
        {
            store.Delete(entry.AdapterId);
            store.Delete(entry.AdapterId);
        }
        Assert.False(store.Exists);
        Assert.Empty(Directory.GetFiles(_dir.File("sub")));
    }

    [Fact]
    public void 항목을_더하고_지울_때마다_나머지는_남는다()
    {
        var store = new RestoreStore(FilePath);
        store.Save(Sample.Saved(AddressMethod.IpCommand, "eth0", null, "192.168.100.1"));
        store.Save(Sample.Saved(AddressMethod.IpCommand, "eth1", null, "192.168.101.1"));
        // 같은 어댑터는 바꿔 넣는다
        store.Save(Sample.Saved(AddressMethod.IpCommand, "eth0"));
        Assert.Equal(["eth0", "eth1"], store.Load().Select(e => e.AdapterId));
        Assert.Empty(store.Load()[0].Addresses);
        Assert.Contains("\"version\": 2", File.ReadAllText(FilePath));

        store.Delete("none");
        store.Delete("eth0");
        Assert.Equal("eth1", Assert.Single(new RestoreStore(FilePath).Load()).AdapterId);
        store.Delete("eth1");
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void 버전_1_파일을_읽고_다음에_쓸_때_버전_2가_된다()
    {
        File.WriteAllText(FilePath, Json(id: "eth0", method: "IpCommand"));
        var store = new RestoreStore(FilePath);
        Assert.Equal("eth0", Assert.Single(store.Load()).AdapterId);
        store.Save(Sample.Saved(AddressMethod.IpCommand, "eth1"));
        Assert.Equal(["eth0", "eth1"], store.Load().Select(e => e.AdapterId));
    }

    [Fact]
    public void 읽지_못하는_파일은_덮어쓰거나_지우지_않는다()
    {
        File.WriteAllText(FilePath, "{}");
        var store = new RestoreStore(FilePath);
        Assert.Throws<InvalidDataException>(() => store.Save(Sample.Saved(AddressMethod.IpCommand, "eth1")));
        Assert.Throws<InvalidDataException>(() => store.Delete("eth1"));
        Assert.Equal("{}", File.ReadAllText(FilePath));
    }

    private static SavedAddress Largest(int i) => new(
        $"{{{i:x8}-2222-3333-4444-555555555555}}", new string('가', 256), AddressMethod.WindowsTemporary,
        Enumerable.Range(1, 16).Select(n => new AddedAddress(IPAddress.Parse($"192.168.{100 + n}.{100 + n}"), 24)).ToArray(), null);

    [Fact]
    public void 가장_긴_항목을_상한까지_담아도_크기_상한_안이다()
    {
        var store = new RestoreStore(FilePath);
        for (var i = 0; i < RestoreStore.MaxEntries; i++) store.Save(Largest(i));
        Assert.Equal(RestoreStore.MaxEntries, store.Load().Count);
        Assert.InRange(new FileInfo(FilePath).Length, 1, RestoreStore.MaxBytes);
        Assert.Throws<InvalidDataException>(() => store.Save(Largest(RestoreStore.MaxEntries)));
        Assert.Equal(RestoreStore.MaxEntries, store.Load().Count);
    }

    private static string Entry(string id = "eth0", string name = "n")
        => $$"""{"adapterId":"{{id}}","adapterName":"{{name}}","method":"IpCommand","addresses":[],"previousConnection":null}""";

    private static string V2(params string[] entries) => $$"""{"version":2,"entries":[{{string.Join(",", entries)}}]}""";

    [Fact]
    public void 버전_2_기본_문서는_정상이다()
    {
        File.WriteAllText(FilePath, V2(Entry(), Entry("eth1")));
        Assert.Equal(2, new RestoreStore(FilePath).Load().Count);
    }

    private static string Json(string id = Sample.WinId, string method = "WindowsTemporary", string name = "Ethernet",
        string addresses = """[{"address":"192.168.100.1","prefix":24}]""", string previous = "null", string extra = "", int version = 1)
        => $$"""{"version":{{version}},"adapterId":"{{id}}","adapterName":"{{name}}","method":"{{method}}","addresses":{{addresses}},"previousConnection":{{previous}}{{extra}}}""";

    [Fact]
    public void 시험용_기본_문서는_정상이다()
    {
        File.WriteAllText(FilePath, Json());
        Assert.NotNull(new RestoreStore(FilePath).Load());
    }

    public static TheoryData<string> Bad() => new()
    {
        "", "null", "[]", "{", "{}",
        Json(version: 2),
        Json(version: 3),
        Json(extra: ",\"entries\":[]"),
        V2(),
        V2("null"),
        V2(Entry(), Entry()),
        V2(Entry("eth0", "a"), Entry("a b")),
        V2(Entry()).Replace("\"version\":2", "\"version\":1"),
        V2(Entry()).Replace("\"version\":2", "\"version\":2,\"adapterId\":\"eth0\""),
        V2(Entry()).Replace("\"version\":2", "\"version\":2,\"version\":2"),
        V2(Enumerable.Range(0, 33).Select(i => Entry($"eth{i}")).ToArray()),
        """{"version":2,"entries":null}""",
        Json(method: "Netsh"),
        Json(method: "7"),
        Json(id: "eth0"),
        Json(id: "-x", method: "IpCommand"),
        Json(id: "a b", method: "NetworkManager"),
        Json(name: "a\\nb"),
        Json(name: new string('a', 300)),
        Json(extra: ",\"command\":\"x\""),
        Json(addresses: "null"),
        Json(addresses: "[null]"),
        Json(addresses: """[{"address":"127.0.0.1","prefix":24}]"""),
        Json(addresses: """[{"address":"::1","prefix":24}]"""),
        Json(addresses: """[{"address":"10.1","prefix":24}]"""),
        Json(addresses: """[{"address":"255.255.255.255","prefix":24}]"""),
        Json(addresses: """[{"address":"192.168.100.1","prefix":33}]"""),
        Json(addresses: """[{"address":"192.168.100.1","prefix":0}]"""),
        Json(addresses: """[{"address":"192.168.100.1","prefix":24},{"address":"192.168.100.1","prefix":24}]"""),
        Json(addresses: "[" + string.Join(",", Enumerable.Range(1, 40).Select(i => $$"""{"address":"10.0.0.{{i}}","prefix":24}""")) + "]"),
        Json(previous: $"\"{Sample.Uuid}\""),
        Json(id: "eth0", method: "NetworkManager", previous: "\"--help\""),
        Json() + new string(' ', 200_000),
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public void 잘못된_내용은_거부한다(string text)
    {
        File.WriteAllText(FilePath, text);
        Assert.Throws<InvalidDataException>(() => new RestoreStore(FilePath).Load());
    }

    [Fact]
    public void 잘못된_값은_저장하지_않는다()
    {
        var store = new RestoreStore(FilePath);
        Assert.Throws<InvalidDataException>(() => store.Save(Sample.Saved(AddressMethod.IpCommand, "bad name")));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Linux에서는_파일이_0644다()
    {
        if (OperatingSystem.IsWindows()) return;
        new RestoreStore(FilePath).Save(Sample.Saved(AddressMethod.IpCommand, "eth0"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public void Linux에서는_심볼릭_링크를_따라가지_않는다()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = _dir.File("target.json");
        File.WriteAllText(target, Json(id: "eth0", method: "IpCommand"));
        File.CreateSymbolicLink(FilePath, target);
        var store = new RestoreStore(FilePath);
        Assert.True(store.Exists);
        Assert.Throws<InvalidDataException>(() => store.Load());
        // 쓰기도 먼저 읽으므로 거부하고 대상은 그대로 둔다
        var before = File.ReadAllText(target);
        Assert.Throws<InvalidDataException>(() => store.Save(Sample.Saved(AddressMethod.IpCommand, "eth1")));
        Assert.Equal(before, File.ReadAllText(target));
    }

    [Fact]
    public void Windows_폴더_권한은_관리자만_쓰고_사용자는_읽는다()
    {
        if (OperatingSystem.IsWindows()) CheckDirectorySecurity();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CheckDirectorySecurity()
    {
        var security = WindowsDirectoryGuard.CreateSecurity();
        var rules = new Dictionary<string, FileSystemRights>();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            rules.Add(rule.IdentityReference.Value, rule.FileSystemRights);
        Assert.Equal(3, rules.Count);
        Assert.True(security.AreAccessRulesProtected);
        Assert.False(rules["S-1-5-32-545"].HasFlag(FileSystemRights.WriteData));
        Assert.Equal("S-1-5-32-544", security.GetOwner(typeof(SecurityIdentifier))!.Value);
    }
}

public sealed class RestoreLockTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void 잠금은_한_번에_하나만_얻는다()
    {
        var store = new RestoreStore(_dir.File("restore.json"));
        using (var first = store.TryLock())
        {
            Assert.NotNull(first);
            Assert.Null(new RestoreStore(_dir.File("restore.json")).TryLock());
        }
        using var again = store.TryLock();
        Assert.NotNull(again);
        Assert.False(store.Exists);
    }
}

/// <summary>방화벽 규칙을 연 어댑터의 기록.</summary>
public sealed class FirewallRecordTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private string FilePath => _dir.File("restore.json");

    [Fact]
    public void 기록은_주소_항목과_따로_남고_둘_다_없으면_파일을_지운다()
    {
        var store = new RestoreStore(FilePath);
        store.SetFirewallAdapter(Sample.WinId, true);
        store.SetFirewallAdapter(Sample.WinId, true);
        Assert.True(store.Exists);
        Assert.Empty(store.Load());
        Assert.Equal([Sample.WinId], new RestoreStore(FilePath).FirewallAdapters);

        store.Save(Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1"));
        store.SetTimeServiceStopped(true);
        store.SetTimeServiceStopped(false);
        Assert.Equal([Sample.WinId], store.FirewallAdapters);
        store.Delete(Sample.WinId);
        Assert.True(File.Exists(FilePath));
        store.Save(Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1"));
        store.SetFirewallAdapter(Sample.WinId, false);
        Assert.Single(store.Load());
        store.Delete(Sample.WinId);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void 기록이_없으면_옛_형식_그대로이고_이름이나_명령은_적지_않는다()
    {
        var store = new RestoreStore(FilePath);
        store.Save(Sample.Saved(AddressMethod.IpCommand, "eth0", null, "192.168.100.1"));
        Assert.DoesNotContain("firewall", File.ReadAllText(FilePath));
        store.SetFirewallAdapter(Sample.WinId, true);
        var text = File.ReadAllText(FilePath);
        Assert.Contains("\"version\": 2", text);
        Assert.Contains("firewallAdapters", text);
        Assert.DoesNotContain("SimpleDhcp", text);
    }

    [Theory]
    [InlineData("""{"version":2,"entries":[],"firewallAdapters":["a b"]}""")]
    [InlineData("""{"version":2,"entries":[],"firewallAdapters":[null]}""")]
    [InlineData("""{"version":2,"entries":[],"firewallAdapters":["eth0","eth0"]}""")]
    [InlineData("""{"version":2,"entries":[],"firewallAdapters":[]}""")]
    [InlineData("""{"version":1,"adapterId":"eth0","adapterName":"n","method":"IpCommand","addresses":[],"firewallAdapters":["eth0"]}""")]
    public void 잘못된_기록은_거부한다(string text)
    {
        File.WriteAllText(FilePath, text);
        Assert.Throws<InvalidDataException>(() => new RestoreStore(FilePath).FirewallAdapters);
    }

    [Fact]
    public void 잘못된_ID와_상한을_넘는_기록은_쓰지_않는다()
    {
        var store = new RestoreStore(FilePath);
        Assert.Throws<InvalidDataException>(() => store.SetFirewallAdapter("x\" name=all", true));
        for (var i = 0; i < RestoreStore.MaxEntries; i++) store.SetFirewallAdapter($"eth{i}", true);
        Assert.Throws<InvalidDataException>(() => store.SetFirewallAdapter("one-more", true));
        Assert.Equal(RestoreStore.MaxEntries, store.FirewallAdapters.Count);
    }
}

/// <summary>먼저 심어 둔 복원 파일은 믿지 않는다(Windows).</summary>
public sealed class RestoreOwnerTests : IDisposable
{
    private const string Admins = "S-1-5-32-544", SystemSid = "S-1-5-18", User = "S-1-5-21-1-2-3-1001";
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private string FilePath => _dir.File("restore.json");
    private const string Valid = """{"version":2,"entries":[],"timeServiceStopped":true}""";

    [Theory]
    [InlineData(Admins, User, true)]
    [InlineData(SystemSid, User, true)]
    [InlineData(User, User, true)] // 권한을 올리지 않은 화면과 시험
    [InlineData(User, Admins, false)] // 관리자 프로세스는 일반 사용자의 파일을 믿지 않는다
    public void 관리자나_시스템이나_지금_만들_파일의_소유자만_믿는다(string owner, string current, bool trusted)
    {
        if (OperatingSystem.IsWindows()) Assert.Equal(trusted, WindowsDirectoryGuard.IsTrustedOwner(owner, current));
    }

    [Fact]
    public void 소유자를_믿을_수_없는_파일은_읽지도_덮어쓰지도_않는다()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(FilePath, Valid);
        var store = new RestoreStore(FilePath) { TrustedOwner = _ => false };
        Assert.True(store.Exists);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Throws<InvalidDataException>(() => store.SetTimeServiceStopped(false));
        Assert.Equal(Valid, File.ReadAllText(FilePath));
    }

    [Fact]
    public void 이_프로그램이_만든_파일은_보호_저장소에서_읽는다()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(FilePath, Valid);
        // 읽기는 폴더 권한을 바꾸지 않는다
        Assert.True(new RestoreStore(FilePath, protectDirectory: true).TimeServiceStopped);
    }
}
