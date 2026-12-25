using System.Runtime.InteropServices;

namespace SimpleDhcp.Platform.Tests;

public class WindowsAddressTests
{
    private sealed class FakeApi : IWindowsIpApi
    {
        public HashSet<IPAddress> Present { get; } = [];
        public Queue<DadState> States { get; } = new();
        public DadState Last { get; set; } = DadState.Preferred;
        public bool LinkUp { get; set; } = true;
        public bool AdapterExists { get; set; } = true;
        public int AddResult { get; set; }
        public int DeleteResult { get; set; }
        public List<string> Log { get; } = [];

        public int Add(Guid adapter, IPAddress address, int prefix)
        {
            Log.Add($"add {address}/{prefix}");
            if (AddResult == 0 && !Present.Add(address)) return 5010;
            return AddResult;
        }

        public DadState? GetState(Guid adapter, IPAddress address)
        {
            if (!AdapterExists || !Present.Contains(address)) return null;
            if (States.Count > 0) Last = States.Dequeue();
            return Last;
        }

        public int Delete(Guid adapter, IPAddress address)
        {
            Log.Add($"delete {address}");
            if (DeleteResult != 0) return DeleteResult;
            return Present.Remove(address) ? 0 : 1168;
        }

        public bool IsLinkUp(Guid adapter) => LinkUp;
        public bool FromDhcp { get; set; }
        public bool IsFromDhcp(Guid adapter, IPAddress address) => FromDhcp;
    }

    private readonly FakeApi _api = new();
    private int _delays;
    private bool _persisted;

    private WindowsAddressConfigurator Create() => new(_api, (_, _) => _persisted, (_, c) =>
    {
        _delays++;
        c.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    });

    [Fact]
    public async Task 강제_종료_뒤_복원_파일의_임시_IP를_새_프로세스가_지운다()
    {
        using var dir = new TempDir();
        var temporary = IPAddress.Parse("10.0.0.250");
        var first = Create();
        var saved = await first.CaptureAsync(Sample.Adapter(), default) with { Addresses = [new AddedAddress(temporary, 24)] };
        new RestoreStore(dir.File("restore.json")).Save(saved);
        await first.AddTemporaryAsync(Sample.Adapter(), temporary, 24, default);
        var users = IPAddress.Parse("10.0.0.5");
        _api.Present.Add(users);

        var store = new RestoreStore(dir.File("restore.json"));
        await Create().RestoreAsync(Assert.Single(store.Load()), default);

        Assert.Equal([users], _api.Present);
    }

    [Fact]
    public void 구조체_크기와_오프셋()
    {
        Assert.Equal(80, Marshal.SizeOf<MibUnicastIpAddressRow>());
        int Offset(string name) => (int)Marshal.OffsetOf<MibUnicastIpAddressRow>(name);
        Assert.Equal(0, Offset(nameof(MibUnicastIpAddressRow.Family)));
        Assert.Equal(4, Offset(nameof(MibUnicastIpAddressRow.Ipv4Address)));
        Assert.Equal(32, Offset(nameof(MibUnicastIpAddressRow.InterfaceLuid)));
        Assert.Equal(40, Offset(nameof(MibUnicastIpAddressRow.InterfaceIndex)));
        Assert.Equal(52, Offset(nameof(MibUnicastIpAddressRow.ValidLifetime)));
        Assert.Equal(60, Offset(nameof(MibUnicastIpAddressRow.OnLinkPrefixLength)));
        Assert.Equal(61, Offset(nameof(MibUnicastIpAddressRow.SkipAsSource)));
        Assert.Equal(64, Offset(nameof(MibUnicastIpAddressRow.DadState)));
        Assert.Equal(72, Offset(nameof(MibUnicastIpAddressRow.CreationTimeStamp)));
    }

    [Fact]
    public async Task 캡처는_아무것도_바꾸지_않는다()
    {
        var saved = await Create().CaptureAsync(Sample.Adapter(), default);
        Assert.Equal((Sample.WinId, AddressMethod.WindowsTemporary, 0, (string?)null),
            (saved.AdapterId, saved.Method, saved.Addresses.Count, saved.PreviousConnection));
        Assert.Empty(_api.Log);
    }

    [Fact]
    public async Task Preferred가_될_때까지_기다린다()
    {
        foreach (var s in new[] { DadState.Tentative, DadState.Tentative, DadState.Preferred }) _api.States.Enqueue(s);
        await Create().ApplyAsync(Sample.Adapter(), Sample.Server, 24, default);
        Assert.Equal(2, _delays);
        Assert.Contains(Sample.Server, _api.Present);
    }

    [Fact]
    public async Task 중복_주소면_지우고_알린다()
    {
        _api.Last = DadState.Duplicate;
        await Assert.ThrowsAsync<AddressConflictException>(() => Create().ApplyAsync(Sample.Adapter(), Sample.Server, 24, default));
        Assert.Empty(_api.Present);
    }

    [Fact]
    public async Task 링크가_없어_Deprecated면_성공이다()
    {
        _api.LinkUp = false;
        _api.Last = DadState.Deprecated;
        await Create().ApplyAsync(Sample.Adapter(), Sample.Server, 24, default);
        Assert.Contains(Sample.Server, _api.Present);
    }

    [Fact]
    public async Task 링크가_없고_계속_Tentative면_주소를_남긴다()
    {
        _api.LinkUp = false;
        _api.Last = DadState.Tentative;
        await Create().ApplyAsync(Sample.Adapter(), Sample.Server, 24, default);
        Assert.Equal(40, _delays);
        Assert.Contains(Sample.Server, _api.Present);
    }

    [Fact]
    public async Task 링크가_있는데_10초_동안_Tentative면_지우고_실패한다()
    {
        _api.Last = DadState.Tentative;
        await Assert.ThrowsAsync<TimeoutException>(() => Create().ApplyAsync(Sample.Adapter(), Sample.Server, 24, default));
        Assert.Equal(40, _delays);
        Assert.Empty(_api.Present);
    }

    [Fact]
    public async Task 기다리다_취소하면_지운다()
    {
        _api.Last = DadState.Tentative;
        using var cancel = new CancellationTokenSource();
        var configurator = new WindowsAddressConfigurator(_api, (_, _) => false, (_, c) =>
        {
            cancel.Cancel();
            return Task.FromCanceled(cancel.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => configurator.ApplyAsync(Sample.Adapter(), Sample.Server, 24, cancel.Token));
        Assert.Empty(_api.Present);
    }

    [Fact]
    public async Task 이미_있는_주소는_건드리지_않는다()
    {
        _api.Present.Add(Sample.Server);
        var configurator = Create();
        await Assert.ThrowsAsync<AddressAlreadyPresentException>(() => configurator.ApplyAsync(Sample.Adapter(), Sample.Server, 24, default));
        await configurator.RemoveTemporaryAsync(Sample.Adapter(), Sample.Server, default);
        Assert.Contains(Sample.Server, _api.Present);
        Assert.DoesNotContain(_api.Log, l => l.StartsWith("delete"));
    }

    [Fact]
    public async Task 추가_실패는_오류다()
    {
        _api.AddResult = 5;
        var e = await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => Create().ApplyAsync(Sample.Adapter(), Sample.Server, 24, default));
        Assert.Equal(5, e.NativeErrorCode);
    }

    [Theory]
    [InlineData("127.0.0.1", 24)]
    [InlineData("224.0.0.1", 24)]
    [InlineData("0.0.0.0", 24)]
    [InlineData("192.168.100.1", 0)]
    [InlineData("192.168.100.1", 31)]
    public async Task 쓸_수_없는_주소는_거부한다(string address, int prefix)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Create().ApplyAsync(Sample.Adapter(), IPAddress.Parse(address), prefix, default));
        Assert.Empty(_api.Log);
    }

    [Fact]
    public async Task 임시_주소는_추가한_것만_지운다()
    {
        var configurator = Create();
        var other = IPAddress.Parse("192.168.0.250");
        await configurator.AddTemporaryAsync(Sample.Adapter(), other, 24, default);
        await configurator.RemoveTemporaryAsync(Sample.Adapter(), other, default);
        await configurator.RemoveTemporaryAsync(Sample.Adapter(), other, default);
        Assert.Single(_api.Log, l => l == "delete 192.168.0.250");
    }

    [Fact]
    public async Task 복원은_기록된_주소만_지우고_두_번_불러도_된다()
    {
        _api.Present.Add(Sample.Server);
        _api.Present.Add(IPAddress.Parse("192.0.2.9"));
        var saved = Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1");
        await Create().RestoreAsync(saved, default);
        await Create().RestoreAsync(saved, default);
        Assert.Equal([IPAddress.Parse("192.0.2.9")], _api.Present);
        Assert.Single(_api.Log);
    }

    [Fact]
    public async Task 사용자가_고정_설정한_주소는_복원해도_지우지_않는다()
    {
        _api.Present.Add(Sample.Server);
        _persisted = true;
        await Create().RestoreAsync(Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1"), default);
        Assert.Contains(Sample.Server, _api.Present);
    }

    [Fact]
    public async Task DHCP로_받은_같은_주소는_지우지_않는다()
    {
        _api.Present.Add(Sample.Server);
        _api.FromDhcp = true;
        await Create().RestoreAsync(Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1"), default);
        Assert.Contains(Sample.Server, _api.Present);
    }

    [Fact]
    public void 실제_API로_루프백_주소를_읽는다()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 읽기 전용. 구조체의 입력 필드 배치가 틀리면 찾지 못한다
        var api = new WindowsIpApi();
        var loopback = Guid.Parse(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Single(n => n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback).Id);
        Assert.Equal(DadState.Preferred, api.GetState(loopback, IPAddress.Loopback));
        Assert.False(api.IsFromDhcp(loopback, IPAddress.Loopback));
        Assert.Null(api.GetState(loopback, IPAddress.Parse("192.0.2.123")));
        Assert.Null(api.GetState(Guid.Parse(Sample.WinId), IPAddress.Loopback));
    }

    [Fact]
    public async Task 복원에_실패하면_알린다()
    {
        _api.Present.Add(Sample.Server);
        _api.DeleteResult = 5;
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
            Create().RestoreAsync(Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1"), default));
    }

    [Fact]
    public async Task 다른_방식의_기록은_거부한다()
        => await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Create().RestoreAsync(Sample.Saved(AddressMethod.IpCommand, "eth0"), default));

    [Fact]
    public void 없는_어댑터의_고정_설정_조회는_false다()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.False(WindowsIpApi.IsPersistedStatic(Sample.WinId, Sample.Server));
    }
}
