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
        Assert.Null(store.Load());
        foreach (var saved in new[]
        {
            Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1", "192.168.0.250"),
            Sample.Saved(AddressMethod.NetworkManager, "eth0", Sample.Uuid, "192.168.100.1"),
            Sample.Saved(AddressMethod.IpCommand, "enp3s0"),
        })
        {
            store.Save(saved);
            var loaded = store.Load()!;
            Assert.Equal((saved.AdapterId, saved.AdapterName, saved.Method, saved.PreviousConnection),
                (loaded.AdapterId, loaded.AdapterName, loaded.Method, loaded.PreviousConnection));
            Assert.Equal(saved.Addresses, loaded.Addresses);
        }
        Assert.Single(Directory.GetFiles(_dir.File("sub")));
        store.Delete();
        store.Delete();
        Assert.False(store.Exists);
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
        Json() + new string(' ', 70_000),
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
        // 쓰기는 링크를 새 파일로 바꾸고 대상은 그대로 둔다
        var before = File.ReadAllText(target);
        store.Save(Sample.Saved(AddressMethod.IpCommand, "eth1"));
        Assert.Equal(before, File.ReadAllText(target));
        Assert.Null(new FileInfo(FilePath).LinkTarget);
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
