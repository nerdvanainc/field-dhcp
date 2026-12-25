using SimpleDhcp.Core.Arp;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

internal static class Arp
{
    public static readonly MacAddress Fixed = new(0x0200000000AA);

    public static byte[] Frame(MacAddress mac, string sender, string target = "192.0.2.1")
    {
        var frame = ArpPacket.BuildProbe(mac, IPAddress.Parse(target));
        IPAddress.Parse(sender).GetAddressBytes().CopyTo(frame, 28);
        return frame;
    }
}

/// <summary>듣기(설계 9.1).</summary>
public sealed class StaticListenTests : IAsyncLifetime
{
    private const string Id = Sample.WinId;
    private readonly Rig _rig = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private async Task<FakeListener> StartAsync()
    {
        Assert.True(await _rig.Session.StartAsync(Rig.Request()));
        await _rig.Until(() => _rig.Listeners.ContainsKey(Id));
        return _rig.Listeners[Id];
    }

    /// <summary>표지 장비가 보고되면 앞의 프레임은 모두 처리된 것이다.</summary>
    private async Task<string[]> Drain(FakeListener listener)
    {
        listener.Deliver(Arp.Frame(new MacAddress(0x0200000000FF), "192.0.2.254"));
        await _rig.Until(() => _rig.Found.Any(f => f.Device.Address.ToString() == "192.0.2.254"));
        return [.. _rig.Found.Select(f => f.Device.Address.ToString()).Where(a => a != "192.0.2.254")];
    }

    [Fact]
    public async Task 동작_중에_들은_장비를_한_번씩_알리고_중지하면_닫는다()
    {
        var listener = await StartAsync();
        listener.Deliver(Arp.Frame(Arp.Fixed, "192.0.2.10"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "192.0.2.10"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "192.0.2.11"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "0.0.0.0", "192.0.2.12"));
        listener.Deliver([1, 2, 3]);
        Assert.Equal(["192.0.2.10", "192.0.2.11", "192.0.2.12"], await Drain(listener));
        Assert.Equal((Id, Arp.Fixed), (_rig.Found[0].Id, _rig.Found[0].Device.Mac));

        await _rig.Session.StopAsync();
        Assert.True(listener.Disposed);
    }

    [Fact]
    public async Task PC_자신과_PC의_IP를_묻는_것은_알리지_않는다()
    {
        var other = Sample.Adapter("{22222222-2222-3333-4444-555555555555}", index: 9, address: IPAddress.Parse("198.51.100.5"))
            with { Mac = new MacAddress(0x020000000002) };
        _rig.Adapters.Set(Sample.Adapter(), other);
        _rig.PcSubnets.Add(new("vpn", "VPN", IPAddress.Parse("198.51.100.200"), 32));
        var listener = await StartAsync();
        listener.Deliver(Arp.Frame(Sample.Mac, "192.0.2.10"));
        listener.Deliver(Arp.Frame(other.Mac, "192.0.2.11"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "0.0.0.0", "192.168.100.1"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "0.0.0.0", "198.51.100.5"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "0.0.0.0", "198.51.100.200"));
        Assert.Empty(await Drain(listener));
    }

    [Fact]
    public async Task DHCP로_받은_장비의_충돌_확인과_알림은_고정_IP가_아니다()
    {
        var known = new Lease(Arp.Fixed, IPAddress.Parse("192.168.100.150"), null,
            _rig.Time.GetUtcNow().AddDays(-2), _rig.Time.GetUtcNow().AddDays(-1));
        Assert.True(await _rig.Session.StartAsync(Rig.Request() with { KnownLeases = [known] }));
        await _rig.Until(() => _rig.Listeners.ContainsKey(Id));
        var listener = _rig.Listeners[Id];
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Sample.Server, IPAddress.Parse("192.168.100.100")));
        await _rig.Until(() => _rig.Leases.Count == 1);

        listener.Deliver(Arp.Frame(Rig.Device, "0.0.0.0", "192.168.100.100"));
        listener.Deliver(Arp.Frame(Rig.Device, "192.168.100.100"));
        // 지난 실행에서 받은 주소를 다시 확인하는 장비
        listener.Deliver(Arp.Frame(Arp.Fixed, "0.0.0.0", "192.168.100.150"));
        Assert.Empty(await Drain(listener));

        // 임대가 끝난 장비가 다른 주소를 쓰면 고정 IP다
        listener.Deliver(Arp.Frame(Arp.Fixed, "192.0.2.20"));
        await _rig.Until(() => _rig.Found.Any(f => f.Device.Address.ToString() == "192.0.2.20"));
    }

    [Fact]
    public async Task 임대가_남은_장비가_다른_IP를_쓰면_고정_IP로_알린다()
    {
        var listener = await StartAsync();
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Sample.Server, IPAddress.Parse("192.168.100.100")));
        await _rig.Until(() => _rig.Leases.Count == 1);

        // 받은 직후에 늦게 온 옛 주소
        listener.Deliver(Arp.Frame(Rig.Device, "192.0.2.20"));
        Assert.Empty(await Drain(listener));

        _rig.Time.Advance(TimeSpan.FromSeconds(11));
        // 묻기만 한 것과, DHCP와 함께 쓰는 자동 사설 주소
        listener.Deliver(Arp.Frame(Rig.Device, "0.0.0.0", "192.0.2.21"));
        listener.Deliver(Arp.Frame(Rig.Device, "169.254.7.7"));
        listener.Deliver(Arp.Frame(Rig.Device, "192.0.2.20"));
        await _rig.Until(() => _rig.Found.Any(f => f.Device.Mac == Rig.Device));
        Assert.Equal("192.0.2.20", Assert.Single(_rig.Found, f => f.Device.Mac == Rig.Device).Device.Address.ToString());
    }

    [Fact]
    public async Task 기억하는_장비_수에는_상한이_있고_한_번만_알린다()
    {
        var listener = await StartAsync();
        for (var i = 0; i < 300; i++)
            listener.Deliver(Arp.Frame(new MacAddress(0x020000010000UL + (ulong)i), $"10.1.{i / 250}.{i % 250 + 1}"));
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.StaticDeviceLimit));
        await _rig.Session.StopAsync();
        Assert.Equal(256, _rig.Found.Count);
        Assert.Equal("256", Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.StaticDeviceLimit).Args[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 듣기가_안_되거나_끊겨도_DHCP는_계속하고_오류를_낸다(bool atStart)
    {
        if (atStart) _rig.ListenFails = new IOException("no capture");
        Assert.True(await _rig.Session.StartAsync(Rig.Request()));
        if (!atStart)
        {
            await _rig.Until(() => _rig.Listeners.ContainsKey(Id));
            _rig.Listeners[Id].Break();
        }
        await _rig.Until(() => _rig.Errors.Contains(ErrorCodes.ListenFailed));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.Transport.Sent.Count == 1);
        Assert.Equal(SessionState.Running, _rig.Session.GetState(Id));
        Assert.Single(_rig.Errors);
    }

    [Fact]
    public async Task 인터페이스가_바뀌면_듣기를_다시_연다()
    {
        var first = await StartAsync();
        _rig.Adapters.Update(Id, a => a with { Index = 11 });
        await _rig.Until(() => _rig.ListenersOpened == 2, TimeSpan.FromSeconds(2));
        Assert.True(first.Disposed);
        _rig.Listeners[Id].Deliver(Arp.Frame(Arp.Fixed, "192.0.2.10"));
        await _rig.Until(() => _rig.Found.Count == 1);
    }
}

/// <summary>훑기와 [연결](설계 9.2, 9.3). 임시 IP가 남지 않는지가 핵심이다.</summary>
public sealed class StaticFindTests : IAsyncLifetime
{
    private const string Id = Sample.WinId, Other = "{22222222-2222-3333-4444-555555555555}";
    private static readonly IPAddress Server = Sample.Server;
    private readonly Rig _rig = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private ServerManager Manager => _rig.Session;
    private FakeAddresses Addresses => _rig.Addresses;

    private async Task Start() => Assert.True(await Manager.StartAsync(Rig.Request()));

    private Task<bool> Find(params string[] subnets) => Manager.FindStaticAsync(Id, subnets);
    private Task<bool> Connect(string device, int prefix = 24) => Manager.ConnectStaticAsync(Id, IPAddress.Parse(device), prefix);

    private string[] Saved => _rig.Store.Entries.SelectMany(e => e.Addresses).Select(a => a.Address.ToString()).ToArray();
    private string[] Temps => Addresses.Temps.Select(t => t.Address.ToString()).ToArray();
    private SessionError OnlyError => Assert.Single(_rig.ErrorList);

    private static AdapterInfo OtherAdapter(string address)
        => Sample.Adapter(Other, index: 9, address: IPAddress.Parse(address)) with { Name = "Office", Mac = new MacAddress(0x020000000002) };

    private async Task AssertClean()
    {
        await Manager.StopAsync();
        Assert.Empty(Addresses.Temps);
        Assert.Empty(_rig.Store.Entries);
    }

    [Fact]
    public async Task 대역마다_기록하고_추가해_훑은_뒤_지우고_기록에서_뺀다()
    {
        await Start();
        var atAdd = new List<bool>();
        var atRemove = new List<bool>();
        Addresses.OnAdd = a => atAdd.Add(Saved.Contains(a.ToString()));
        Addresses.OnRemove = a => atRemove.Add(Saved.Contains(a.ToString()));
        _rig.Network.Hosts["192.168.1.20"] = Arp.Fixed;
        _rig.Network.Hosts["10.0.0.7"] = new MacAddress(0x0200000000BB);
        _rig.Network.Hosts["10.0.0.8"] = Sample.Mac; // PC 자신

        Assert.True(await Find("192.168.1.0/24", "10.0.0.0/24"));

        Assert.Equal([true, true], atAdd);
        Assert.Equal([true, true], atRemove);
        Assert.Equal(["192.168.1.250", "10.0.0.250"], Addresses.Added.Select(a => a.Address.ToString()));
        Assert.All(Addresses.Added, a => Assert.Equal(24, a.Prefix));
        Assert.Empty(Temps);
        Assert.Equal(["192.168.100.1"], Saved);
        Assert.Equal(["192.168.1.20", "10.0.0.7"], _rig.Found.Select(f => f.Device.Address.ToString()));
        Assert.Equal(506, _rig.Network.Count); // 대역마다 자신을 뺀 253개
        Assert.Equal([new(1, 2, "192.168.1.0/24", false), new(2, 2, "10.0.0.0/24", false), new FindProgress(2, 2, null, true)],
            _rig.Progress);
        Assert.Empty(_rig.Errors);
        await AssertClean();
    }

    [Fact]
    public async Task 서버의_대역은_임시_IP_없이_훑고_부여한_장비는_뺀다()
    {
        await Start();
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, IPAddress.Parse("192.168.100.100")));
        await _rig.Until(() => _rig.Leases.Count == 1);
        _rig.Network.Hosts["192.168.100.100"] = Rig.Device;
        _rig.Network.Hosts["192.168.100.30"] = Arp.Fixed;

        Assert.True(await Find("192.168.100.0/24"));

        Assert.Empty(Addresses.Added);
        Assert.All(_rig.Network.Probed, p => Assert.Equal(Server, p.Source));
        Assert.Equal("192.168.100.30", Assert.Single(_rig.Found).Device.Address.ToString());
    }

    [Fact]
    public async Task 다른_어댑터와_다른_대역의_PC_주소와_겹치면_건너뛰고_알린다()
    {
        _rig.Adapters.Set(Sample.Adapter(), OtherAdapter("192.168.1.5"));
        _rig.PcSubnets.Add(new("vpn", "VPN", IPAddress.Parse("10.9.9.9"), 8));
        await Start();

        Assert.True(await Find("192.168.1.0/24", "10.0.0.0/24", "192.168.2.0/24"));

        Assert.Equal(["192.168.2.250"], Addresses.Added.Select(a => a.Address.ToString()));
        var skipped = _rig.NoticeList.Where(n => n.Code == NoticeCodes.FindSkippedOverlap).ToList();
        Assert.Equal([["192.168.1.0/24", "Office"], ["10.0.0.0/24", "VPN"]], skipped.Select(n => n.Args.ToArray()));
        await AssertClean();
    }

    [Fact]
    public async Task 동작_중인_다른_서버의_대역은_건너뛴다()
    {
        _rig.Adapters.Set(Sample.Adapter(), Sample.Adapter(Other, index: 9) with { Name = "LAN B", Mac = new MacAddress(0x020000000002) });
        await Start();
        Assert.True(await Manager.StartAsync(Rig.Request(server: "192.168.101.1") with { AdapterId = Other }));
        // 어댑터 목록에 아직 반영되지 않은 때
        _rig.Adapters.Update(Other, a => a with { Address = null, PrefixLength = 0, Addresses = [] });

        Assert.True(await Find("192.168.101.0/24"));

        Assert.Empty(Addresses.Added);
        Assert.Equal(["192.168.101.0/24", "LAN B"], Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.FindSkippedOverlap).Args);
    }

    private string[] FoundAddresses => _rig.Found.Select(f => f.Device.Address.ToString()).ToArray();

    [Fact]
    public async Task 훑기에서_응답한_장비는_이미_알렸어도_훑을_때마다_다시_알린다()
    {
        await Start();
        await _rig.Until(() => _rig.Listeners.ContainsKey(Id));
        var listener = _rig.Listeners[Id];
        _rig.Network.Hosts["10.0.0.7"] = Arp.Fixed;
        listener.Deliver(Arp.Frame(Arp.Fixed, "10.0.0.7"));
        await _rig.Until(() => _rig.Found.Count == 1);

        Assert.True(await Find("10.0.0.0/24", "10.0.0.0/24"));
        Assert.Equal(2, _rig.Found.Count); // 한 번의 훑기에서는 한 번
        Assert.True(await Find("10.0.0.0/24"));
        Assert.Equal(3, _rig.Found.Count);

        // 듣기는 한 번만 알린다
        listener.Deliver(Arp.Frame(Arp.Fixed, "10.0.0.7"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "10.0.0.8"));
        await _rig.Until(() => _rig.Found.Count == 4);
        Assert.Equal("10.0.0.8", FoundAddresses[^1]);
    }

    [Fact]
    public async Task 다시_알리는_것은_상한을_쓰지_않는다()
    {
        await Start();
        await _rig.Until(() => _rig.Listeners.ContainsKey(Id));
        for (var i = 0; i < 256; i++)
            _rig.Listeners[Id].Deliver(Arp.Frame(new MacAddress(0x020000010000UL + (ulong)i),
                i == 0 ? "10.1.0.1" : $"10.5.{i / 250}.{i % 250 + 1}"));
        await _rig.Until(() => _rig.Found.Count == 256);
        _rig.Network.Hosts["10.1.0.1"] = new MacAddress(0x020000010000UL);
        _rig.Network.Hosts["10.1.0.200"] = Arp.Fixed; // 새 장비는 상한에 걸린다

        Assert.True(await Find("10.1.0.0/24"));

        Assert.Equal(257, _rig.Found.Count);
        Assert.Equal("10.1.0.1", FoundAddresses[^1]);
        Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.StaticDeviceLimit);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    [InlineData(254, true)]
    public async Task 여러_주소에_답하는_장비는_8개부터_알리지_않고_대역에_한_번_알린다(int count, bool hidden)
    {
        await Start();
        for (var i = 1; i <= count; i++) _rig.Network.Hosts[$"10.0.0.{i}"] = Rig.Device;
        if (count < 254) _rig.Network.Hosts["10.0.0.100"] = Arp.Fixed;
        _rig.Network.Hosts["10.0.1.9"] = Arp.Fixed;

        Assert.True(await Find("10.0.0.0/24", "10.0.1.0/24"));

        Assert.Equal(hidden ? 0 : count, _rig.Found.Count(f => f.Device.Mac == Rig.Device));
        Assert.Contains("10.0.1.9", FoundAddresses);
        if (count < 254) Assert.Contains("10.0.0.100", FoundAddresses);
        var notices = _rig.NoticeList.Where(n => n.Code == NoticeCodes.FindAnswersAll).ToList();
        if (hidden) Assert.Equal(["10.0.0.0/24", Rig.Device.ToString()], Assert.Single(notices).Args);
        else Assert.Empty(notices);
    }

    [Fact]
    public async Task 훑는_동안_들은_그_대역의_응답은_모아서_함께_가려낸다()
    {
        await Start();
        await _rig.Until(() => _rig.Listeners.ContainsKey(Id));
        var listener = _rig.Listeners[Id];
        for (var i = 1; i < 255; i++) _rig.Network.Hosts[$"10.0.0.{i}"] = Rig.Device;
        _rig.Network.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var find = Find("10.0.0.0/24");
        await _rig.Until(() => _rig.Network.Count > 0);

        for (var i = 1; i <= 20; i++) listener.Deliver(Arp.Frame(Rig.Device, $"10.0.0.{i}"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "192.0.2.10")); // 다른 대역은 바로 알린다
        await _rig.Until(() => _rig.Found.Count == 1);
        _rig.Network.Gate.SetResult();
        Assert.True(await find);

        // 뒤늦게 온 것도 알리지 않는다
        listener.Deliver(Arp.Frame(Rig.Device, "10.0.0.5"));
        listener.Deliver(Arp.Frame(Arp.Fixed, "192.0.2.11"));
        await _rig.Until(() => _rig.Found.Count == 2);
        Assert.Equal(["192.0.2.10", "192.0.2.11"], FoundAddresses);
    }

    [Fact]
    public async Task 훑기를_취소하면_그때까지_모인_것을_알린다()
    {
        await Start();
        _rig.Network.Hosts["10.0.0.7"] = Arp.Fixed;
        _rig.Network.Silent.Add("10.0.0.200");
        var find = Find("10.0.0.0/24");
        await _rig.Until(() => _rig.Network.Count == 253);
        await Task.Delay(100);
        Assert.Empty(_rig.Found); // 대역을 다 훑기 전에는 알리지 않는다
        await Manager.CancelFindAsync(Id);
        Assert.False(await find);
        Assert.Equal(["10.0.0.7"], FoundAddresses);
        await AssertClean();
    }

    [Fact]
    public async Task PC의_대역을_읽지_못하면_임시_IP가_필요한_훑기는_건너뛰고_연결은_거부한다()
    {
        _rig.Adapters.Set(Sample.Adapter(), OtherAdapter("10.0.0.5"));
        await Start();
        _rig.PcSubnetsFail = true;

        Assert.True(await Find("10.0.0.0/24", "192.168.100.0/24"));

        Assert.Empty(Addresses.Added);
        var skipped = Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.FindSkippedFailed);
        Assert.Equal("10.0.0.0/24", skipped.Args[0]);
        // 서버의 대역은 임시 IP가 없어도 훑는다
        Assert.NotEmpty(_rig.Network.Probed);
        Assert.True(await Connect("192.168.100.7"));
        Assert.False(await Connect("10.0.0.7"));
        Assert.Equal(ErrorCodes.ConnectFailed, OnlyError.Code);
        Assert.Empty(Addresses.Added);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("in-use-before")]
    [InlineData("in-use-after")]
    [InlineData("present")]
    public async Task 쓰이는_주소면_다른_주소를_고르고_남의_주소는_지우지_않는다(string how)
    {
        await Start();
        var taken = IPAddress.Parse("10.0.0.250");
        if (how == "conflict") Addresses.FailAdd["10.0.0.250"] = new AddressConflictException(taken);
        else if (how == "present") Addresses.FailAdd["10.0.0.250"] = new AddressAlreadyPresentException(taken);
        else if (how == "in-use-before") _rig.Network.InUse.Add("10.0.0.250");
        else _rig.Network.InUseAfterAdd.Add("10.0.0.250");

        Assert.True(await Find("10.0.0.0/24"));

        string[] tried = how == "in-use-before" ? ["10.0.0.249"] : ["10.0.0.250", "10.0.0.249"];
        Assert.Equal(tried, Addresses.Added.Select(a => a.Address.ToString()));
        Assert.All(_rig.Network.Probed, p => Assert.Equal("10.0.0.249", p.Source.ToString()));
        // 추가되지 않은 주소(이미 있음, 충돌)는 지우지 않는다. 추가하고 보니 쓰이던 주소는 지운다
        Assert.Equal(how == "in-use-after" ? ["10.0.0.250", "10.0.0.249"] : ["10.0.0.249"], Addresses.Removed.Select(a => a.ToString()));
        Assert.Equal(["192.168.100.1"], Saved);
        await AssertClean();
    }

    [Fact]
    public async Task 이미_어댑터에_있는_주소는_후보로_삼지_않는다()
    {
        _rig.Adapters.Set(Sample.Adapter(), OtherAdapter("198.51.100.5") with { Addresses = [IPAddress.Parse("10.0.0.250")] });
        _rig.PcSubnets.Add(new(Other, "Office", IPAddress.Parse("10.0.0.250"), 32));
        await Start();
        Assert.True(await Manager.ConnectStaticAsync(Id, IPAddress.Parse("10.0.1.9"), 24));
        Assert.DoesNotContain(Addresses.Added, a => a.Address.ToString() == "10.0.0.250");
    }

    [Fact]
    public async Task 쓸_주소가_없으면_그_대역만_건너뛴다()
    {
        await Start();
        for (var i = 1; i < 255; i++) _rig.Network.InUse.Add($"10.0.0.{i}");

        Assert.True(await Find("10.0.0.0/24", "10.0.1.0/24"));

        Assert.Equal("10.0.0.0/24", Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.FindSkippedFailed).Args[0]);
        Assert.All(_rig.Network.Probed, p => Assert.Equal("10.0.1.250", p.Source.ToString()));
        await AssertClean();
    }

    [Theory]
    [InlineData("192.0.2.0/24")]
    [InlineData("10.0.0.0/16")]
    [InlineData("")]
    public async Task 잘못된_대역은_권한_쪽에서_거부한다(string subnet)
    {
        await Start();
        Assert.False(await Find(subnet == "" ? [] : [subnet]));
        Assert.Equal(ErrorCodes.FindInvalid, OnlyError.Code);
        Assert.Empty(Addresses.Added);
    }

    [Fact]
    public async Task 동작_중이_아니면_훑기와_연결을_거부한다()
    {
        Assert.False(await Find("10.0.0.0/24"));
        Assert.False(await Connect("10.0.0.5"));
        await Manager.CancelFindAsync(Id);
        Assert.Equal([ErrorCodes.StaticNotRunning, ErrorCodes.StaticNotRunning], _rig.Errors);
        Assert.Empty(Addresses.Added);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("token")]
    [InlineData("stop")]
    [InlineData("dispose")]
    [InlineData("link-down")]
    [InlineData("other-server")]
    [InlineData("transport-broken")]
    public async Task 훑는_중의_어떤_종료에도_임시_IP가_남지_않는다(string how)
    {
        await Start();
        _rig.Network.Hang = true;
        using var cancel = new CancellationTokenSource();
        var find = Manager.FindStaticAsync(Id, ["10.0.0.0/24", "10.0.1.0/24"], cancel.Token);
        await _rig.Network.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["10.0.0.250"], Temps);
        Assert.False(await Find("10.0.2.0/24"));
        Assert.Equal(ErrorCodes.FindBusy, OnlyError.Code);

        switch (how)
        {
            case "cancel": await Manager.CancelFindAsync(Id); break;
            case "token": await cancel.CancelAsync(); break;
            case "stop": await Manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); break;
            case "dispose": await Manager.DisposeAsync(); break;
            case "link-down":
                _rig.Adapters.Update(Id, a => a with { IsUp = false });
                await _rig.Until(() => find.IsCompleted, TimeSpan.FromSeconds(2));
                break;
            case "other-server":
                _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, IPAddress.Parse("192.168.100.9")));
                break;
            case "transport-broken": _rig.Transport.Break(); break;
        }

        Assert.False(await find.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Temps);
        Assert.DoesNotContain("10.0.0.250", Saved);
        Assert.Equal(new FindProgress(0, 2, null, true), _rig.Progress[^1]);
        await AssertClean();
    }

    [Fact]
    public async Task 확인하다_예외가_나도_지운다()
    {
        await Start();
        _rig.Network.Fail = new InvalidOperationException("probe broke");
        Assert.False(await Find("10.0.0.0/24"));
        Assert.Equal(ErrorCodes.FindFailed, OnlyError.Code);
        Assert.Empty(Temps);
        Assert.Equal(["192.168.100.1"], Saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 추가하는_중에_중지해도_남지_않고_바로_끝난다(bool connect)
    {
        await Start();
        _rig.Steps.HangAt = "add-temp";
        var pending = connect ? Connect("10.0.0.5") : Find("10.0.0.0/24");
        await _rig.Steps.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("10.0.0.250", Saved); // 추가하기 전에 적었다
        await Manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await pending);
        Assert.Empty(Temps);
        Assert.Empty(_rig.Store.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 복원_파일에_적지_못하면_추가하지_않는다(bool connect)
    {
        await Start();
        _rig.Steps.Fail["save"] = new IOException("disk full");
        Assert.False(await (connect ? Connect("10.0.0.5") : Find("10.0.0.0/24")));
        Assert.Equal(connect ? ErrorCodes.ConnectFailed : ErrorCodes.FindFailed, OnlyError.Code);
        Assert.Empty(Addresses.Added);
        // 서버 주소의 복원 항목은 남는다
        Assert.Equal(["192.168.100.1"], Saved);
    }

    [Fact]
    public async Task 지우지_못하면_기록에_남기고_중지할_때_되돌린다()
    {
        await Start();
        _rig.Steps.Fail["remove-temp"] = new IOException("busy");
        Assert.True(await Find("10.0.0.0/24"));
        Assert.Equal(ErrorCodes.TemporaryRemoveFailed, OnlyError.Code);
        Assert.Contains("10.0.0.250", Saved);
        await AssertClean();
    }

    [Fact]
    public async Task 강제_종료_때_남은_기록으로_다음_실행이_지운다()
    {
        await Start();
        Assert.True(await Connect("10.0.1.9"));
        _rig.Network.Hang = true;
        var find = Find("10.0.0.0/24");
        await _rig.Network.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var onDisk = _rig.Store.Entries.ToArray(); // 이 순간에 꺼지면 남는 것

        await using var next = new Rig();
        next.Store.Seed(onDisk);
        Assert.True(await next.Session.RestoreAsync());
        Assert.Equal(["192.168.100.1", "10.0.1.250", "10.0.0.250"],
            next.Addresses.Restored!.Addresses.Select(a => a.Address.ToString()));
        Assert.Empty(next.Store.Entries);
        await Manager.StopAsync();
        await find;
    }

    [Theory]
    [InlineData(AddressMethod.WindowsTemporary, null)]
    [InlineData(AddressMethod.NetworkManager, Sample.Uuid)]
    public async Task 고정_IP_어댑터에도_항목을_만들고_원래_연결은_건드리지_않는다(AddressMethod method, string? previous)
    {
        _rig.Adapters.Set(Sample.Adapter(address: Server));
        Addresses.Method = method;
        Addresses.PreviousConnection = previous;
        await Start();
        Assert.Empty(_rig.Store.Entries);

        Assert.True(await Connect("10.0.0.5"));
        var entry = Assert.Single(_rig.Store.Entries);
        Assert.Equal((method, (string?)null), (entry.Method, entry.PreviousConnection));
        Assert.Equal(["10.0.0.250"], Saved);

        Assert.True(await Find("10.0.1.0/24"));
        Assert.Equal(["10.0.0.250"], Saved);
        await AssertClean();
        Assert.Equal(["10.0.0.250"], Addresses.Restored!.Addresses.Select(a => a.Address.ToString()));
        Assert.Null(Addresses.Restored.PreviousConnection);
    }

    [Fact]
    public async Task 고정_IP_어댑터에서_훑기만_하면_항목이_남지_않는다()
    {
        _rig.Adapters.Set(Sample.Adapter(address: Server));
        await Start();
        Assert.True(await Find("10.0.0.0/24"));
        Assert.Empty(_rig.Store.Entries);
        await Manager.StopAsync();
        Assert.Equal(0, _rig.Steps.Count("restore"));
    }

    [Fact]
    public async Task 연결은_같은_대역의_임시_IP를_더하고_중지할_때_지운다()
    {
        await Start();
        Assert.True(await Connect("10.0.0.5", 16));
        Assert.True(await Connect("10.0.7.7", 16)); // 이미 같은 대역이 있다
        Assert.True(await Connect("192.168.100.77")); // 서버의 대역
        var added = Assert.Single(Addresses.Added);
        Assert.Equal(("10.0.0.250", 16), (added.Address.ToString(), added.Prefix));
        var notice = Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.StaticAddressAdded);
        Assert.Equal(["10.0.0.250/16", "10.0.0.5"], notice.Args);
        Assert.Equal(["192.168.100.1", "10.0.0.250"], Saved);
        Assert.Empty(Addresses.Removed);
        Assert.Empty(_rig.Errors);
        await AssertClean();
    }

    [Fact]
    public async Task 연결한_대역은_임시_IP를_더_만들지_않고_훑는다()
    {
        await Start();
        Assert.True(await Connect("10.0.0.5"));
        Assert.True(await Find("10.0.0.0/24"));
        Assert.Single(Addresses.Added);
        Assert.Equal(["10.0.0.250"], Temps);
    }

    [Fact]
    public async Task 훑는_대역의_임시_IP를_연결의_주소로_치지_않는다()
    {
        await Start();
        _rig.Network.Hang = true;
        var find = Find("10.0.0.0/24");
        await _rig.Network.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await Connect("10.0.0.5"));
        await Manager.CancelFindAsync(Id);
        await find;
        Assert.Equal(["10.0.0.249"], Temps);
    }

    [Theory]
    [InlineData("10.0.0.5", 15)]
    [InlineData("10.0.0.5", 31)]
    [InlineData("10.0.0.0", 24)]
    [InlineData("10.0.0.255", 24)]
    [InlineData("224.0.0.5", 24)]
    [InlineData("127.0.0.5", 24)]
    [InlineData("192.168.100.1", 24)]
    public async Task 잘못된_연결_요청은_거부한다(string device, int prefix)
    {
        await Start();
        Assert.False(await Connect(device, prefix));
        Assert.Equal(ErrorCodes.ConnectInvalid, OnlyError.Code);
        Assert.Empty(Addresses.Added);
    }

    [Fact]
    public async Task 다른_어댑터와_겹치면_연결을_거절한다()
    {
        _rig.Adapters.Set(Sample.Adapter(), OtherAdapter("10.0.3.5"));
        await Start();
        Assert.False(await Connect("10.0.0.5", 16));
        Assert.Equal((ErrorCodes.ConnectOverlap, "Office"), (OnlyError.Code, OnlyError.Args[0]));
        Assert.Empty(Addresses.Added);
    }

    [Fact]
    public async Task 연결은_어댑터마다_8개까지다()
    {
        await Start();
        for (var i = 0; i < 8; i++) Assert.True(await Connect($"10.0.{i}.5"));
        Assert.False(await Connect("10.0.8.5"));
        Assert.Equal((ErrorCodes.ConnectLimit, "8"), (OnlyError.Code, OnlyError.Args[0]));
        Assert.Equal(8, Temps.Length);
        await AssertClean();
    }

    [Fact]
    public async Task 연결의_임시_IP가_사라지면_다시_넣는다()
    {
        await Start();
        Assert.True(await Connect("10.0.0.5"));
        Addresses.Lose(Id, IPAddress.Parse("10.0.0.250"));
        _rig.Adapters.RaiseChanged();
        await _rig.Until(() => Temps.Length == 1);
        Assert.DoesNotContain(_rig.Notices, n => n is NoticeCodes.AddressMissing or NoticeCodes.AddressReapplied);
        await AssertClean();
    }

    [Fact]
    public async Task 링크가_끊겨도_연결의_주소는_중지할_때까지_남고_중지하면_지운다()
    {
        await Start();
        Assert.True(await Connect("10.0.0.5"));
        _rig.Adapters.Update(Id, a => a with { IsUp = false });
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.LinkDown), TimeSpan.FromSeconds(2));
        Assert.Equal(["10.0.0.250"], Temps);
        await AssertClean();
    }

    [Fact]
    public async Task 연결한_대역에는_다른_서버를_켤_수_없다()
    {
        _rig.Adapters.Set(Sample.Adapter(), Sample.Adapter(Other, index: 9) with { Name = "LAN B", Mac = new MacAddress(0x020000000002) });
        await Start();
        Assert.True(await Connect("192.168.101.5"));
        _rig.Adapters.Update(Id, a => a with { Address = Server, Addresses = [] });
        Assert.False(await Manager.StartAsync(Rig.Request(server: "192.168.101.1") with { AdapterId = Other }));
        Assert.Equal(ErrorCodes.SubnetOverlap, OnlyError.Code);
    }

    [Fact]
    public async Task 임시_IP가_대표_주소가_되어도_감시는_반응하지_않는다()
    {
        await Start();
        Assert.True(await Connect("10.0.0.5"));
        _rig.Adapters.Update(Id, a => a with
        {
            Address = IPAddress.Parse("10.0.0.250"), PrefixLength = 24, Addresses = [Server, IPAddress.Parse("10.0.0.250")],
        });
        for (var i = 0; i < 5; i++)
        {
            _rig.Time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(20);
        }
        Assert.Equal([NoticeCodes.StaticAddressAdded], _rig.Notices);
        Assert.Equal(1, _rig.Steps.Count("apply"));
        Assert.Equal(1, _rig.Steps.Count("transport"));
    }
}
