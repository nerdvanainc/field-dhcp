using System.ComponentModel;
using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

public sealed class ServerSessionTests : IAsyncLifetime
{
    private readonly Rig _rig = new();
    private static readonly IPAddress Server = Sample.Server;
    private static readonly IPAddress Offered = IPAddress.Parse("192.168.100.100");
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private Steps Steps => _rig.Steps;
    private ServerManager Session => _rig.Session;
    private SessionState State => _rig.Session.GetState(Sample.WinId);
    private Task<bool> Start(SessionRequest? request = null) => Session.StartAsync(request ?? Rig.Request());
    private void AssertCleanStop()
    {
        Assert.Equal(SessionState.Stopped, State);
        Assert.Null(_rig.Store.Saved);
        Assert.False(_rig.Store.Locked);
        Assert.All(_rig.Transports, t => Assert.True(t.Disposed));
        Assert.All(_rig.Probes, p => Assert.True(p.Disposed));
    }

    [Fact]
    public async Task 검사_저장_적용_방화벽_수신_순서로_시작하고_거꾸로_되돌린다()
    {
        Assert.True(await Start());
        Assert.Equal(["fw-record", "detect", "capture", "save", "apply", "open", "transport"], Steps.Log);
        Assert.Equal([new AddedAddress(Server, 24)], _rig.Store.Saved!.Addresses);
        Assert.Equal([SessionState.Checking, SessionState.Starting, SessionState.Running], _rig.States);

        await Session.StopAsync();
        Assert.Equal(["transport-dispose", "close", "fw-forget", "restore", "delete"], Steps.Log.Skip(7));
        Assert.Equal([SessionState.Stopping, SessionState.Stopped], _rig.States.Skip(3));
        Assert.Empty(_rig.Errors);
        AssertCleanStop();
        await Session.StopAsync();
        Assert.Equal(1, Steps.Count("restore"));
    }

    [Theory]
    [InlineData("detect", false)]
    [InlineData("capture", false)]
    [InlineData("save", false)]
    [InlineData("apply", true)]
    [InlineData("open", true)]
    [InlineData("transport", true)]
    public async Task 어느_단계에서_실패해도_한_것만_되돌린다(string step, bool restores)
    {
        Steps.Fail[step] = new Win32Exception(5, "boom");
        // 검사 실패는 "확인하지 못함"이라 사용자의 확인 없이는 멈춘다
        Assert.False(await Start());
        Assert.Equal(restores ? 1 : 0, Steps.Count("restore"));
        // 검사 규칙을 지운 것을 확인하려고 어느 단계에서 실패해도 닫는다
        Assert.Equal(1, Steps.Count("close"));
        Assert.NotEmpty(_rig.Errors);
        AssertCleanStop();
    }

    [Theory]
    [InlineData("detect", false)]
    [InlineData("capture", false)]
    [InlineData("apply", true)]
    [InlineData("open", true)]
    public async Task 어느_단계_도중에_취소해도_되돌린다(string step, bool restores)
    {
        Steps.HangAt = step;
        using var cancel = new CancellationTokenSource();
        var start = Session.StartAsync(Rig.Request(), cancel.Token);
        await Steps.Hanging.Task;
        cancel.Cancel();
        Assert.False(await start);
        Assert.Equal(restores ? 1 : 0, Steps.Count("restore"));
        Assert.Empty(_rig.Errors);
        AssertCleanStop();
    }

    [Fact]
    public async Task 시작_도중의_중지는_시작을_취소한다()
    {
        Steps.HangAt = "open";
        var start = Start();
        await Steps.Hanging.Task;
        await Session.StopAsync();
        Assert.False(await start);
        Assert.Equal(1, Steps.Count("restore"));
        AssertCleanStop();
    }

    [Theory]
    [InlineData("transport-dispose")]
    [InlineData("close")]
    [InlineData("restore")]
    [InlineData("delete")]
    public async Task 되돌리기_한_단계가_실패해도_나머지는_계속한다(string step)
    {
        Assert.True(await Start());
        Steps.Fail[step] = new IOException("boom");
        await Session.StopAsync();
        Assert.Equal(1, Steps.Count("close"));
        Assert.Equal(1, Steps.Count("restore"));
        // 주소 복원에 실패하면 복원 파일을 남긴다
        Assert.Equal(step == "restore" ? 0 : 1, Steps.Count("delete"));
        Assert.Equal(step is "restore" or "delete", _rig.Store.Saved is not null);
        Assert.Equal(step == "transport-dispose" ? SessionState.Stopped : SessionState.Faulted, State);
        Assert.False(_rig.Store.Locked);
    }

    [Fact]
    public async Task 복원에_실패하면_복원_명령으로_다시_할_수_있다()
    {
        Assert.True(await Start());
        Steps.Fail["restore"] = new IOException("boom");
        await Session.StopAsync();
        Assert.Equal(ErrorCodes.RestoreFailed, Assert.Single(_rig.Errors));

        Assert.False(await Session.RestoreAsync());
        Assert.Equal(SessionState.Faulted, State);
        Steps.Fail.Clear();
        Assert.True(await Session.RestoreAsync());
        Assert.Equal(NoticeCodes.Restored, _rig.Notices[^1]);
        AssertCleanStop();
        Assert.True(await Session.RestoreAsync());
        Assert.Equal(NoticeCodes.NothingToRestore, _rig.Notices[^1]);
    }

    [Fact]
    public async Task 동작_중에는_복원과_재시작을_거부한다()
    {
        Assert.True(await Start());
        Assert.False(await Session.RestoreAsync());
        Assert.False(await Start());
        Assert.Equal([ErrorCodes.AlreadyRunning, ErrorCodes.AlreadyRunning], _rig.Errors);
        Assert.Equal(SessionState.Running, State);
        Assert.Equal(0, Steps.Count("restore"));
    }

    [Fact]
    public async Task 다른_프로세스가_동작_중이면_아무것도_하지_않는다()
    {
        _rig.Store.LockTaken = true;
        _rig.Store.Saved = Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1");
        Assert.False(await Start());
        Assert.False(await Session.RestoreAsync());
        Assert.Equal([ErrorCodes.AnotherInstance, ErrorCodes.AnotherInstance], _rig.Errors);
        Assert.Empty(Steps.Log);
    }

    [Fact]
    public async Task 이미_있는_주소는_기록에서_빼고_계속한다()
    {
        Steps.Fail["apply"] = new AddressAlreadyPresentException(Server);
        Assert.True(await Start());
        Assert.Equal(2, _rig.Store.History.Count);
        Assert.Empty(_rig.Store.Saved!.Addresses);
        Assert.Contains(NoticeCodes.AddressAlreadyPresent, _rig.Notices);
        await Session.StopAsync();
        Assert.Empty(_rig.Addresses.Restored!.Addresses);
        AssertCleanStop();
    }

    [Fact]
    public async Task 남은_복원_파일은_먼저_되돌린다()
    {
        _rig.Store.Saved = Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.0.250");
        Assert.True(await Start());
        Assert.Equal(["load", "restore", "delete", "fw-record", "detect", "capture", "save", "apply"], Steps.Log.Take(8));
        Assert.Contains(NoticeCodes.RestoredLeftover, _rig.Notices);
    }

    [Theory]
    [InlineData("load", "restore-file-invalid")]
    [InlineData("restore", "restore-failed")]
    public async Task 남은_복원_파일을_되돌리지_못하면_시작하지_않는다(string step, string code)
    {
        _rig.Store.Saved = Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.0.250");
        Steps.Fail[step] = new InvalidDataException("boom");
        Assert.False(await Start());
        Assert.Equal(code, Assert.Single(_rig.Errors));
        Assert.Equal(SessionState.Faulted, State);
        Assert.NotNull(_rig.Store.Saved);
        Assert.Equal(0, Steps.Count("detect"));
        Assert.Equal(0, Steps.Count("save"));
    }

    [Fact]
    public async Task 어댑터의_고정_IP와_같으면_주소를_바꾸지_않는다()
    {
        _rig.Adapters.Set(Sample.Adapter(address: Server));
        Assert.True(await Start());
        Assert.Equal(["fw-record", "detect", "open", "transport"], Steps.Log);
        await Session.StopAsync();
        Assert.Equal(0, Steps.Count("restore"));
        AssertCleanStop();
    }

    [Theory]
    [InlineData("192.168.0.10", 24)]
    [InlineData("192.168.100.1", 16)]
    public async Task 고정_IP가_있는데_다른_설정을_요청하면_거부한다(string address, int prefix)
    {
        _rig.Adapters.Set(Sample.Adapter(address: IPAddress.Parse(address)) with { PrefixLength = prefix });
        Assert.False(await Start());
        var error = Assert.Single(_rig.ErrorList);
        Assert.Equal(ErrorCodes.StaticAddressMismatch, error.Code);
        Assert.Equal([address, prefix.ToString()], error.Args);
        Assert.Empty(Steps.Log);
    }

    [Fact]
    public async Task 잘못된_설정과_없는_어댑터는_거부한다()
    {
        Assert.False(await Start(Rig.Request() with { AdapterId = "none" }));
        var bad = Rig.Request();
        Assert.False(await Start(bad with { Config = bad.Config with { PoolFirst = IPAddress.Parse("10.0.0.1") } }));
        Assert.Equal([ErrorCodes.AdapterNotFound, ErrorCodes.ConfigInvalid], _rig.Errors);
        Assert.Equal(["pool-subnet"], _rig.ErrorList[1].Args);
        Assert.Empty(Steps.Log);
    }

    [Fact]
    public async Task 다른_서버가_있으면_확인_표시가_있어도_시작하지_않는다()
    {
        _rig.Detector.Result = new(OtherServerStatus.Found, IPAddress.Parse("192.168.100.9"), null);
        Assert.False(await Start(Rig.Request(unverified: true, connected: true)));
        var error = Assert.Single(_rig.ErrorList);
        Assert.Equal((ErrorCodes.OtherServer, "192.168.100.9"), (error.Code, error.Args[0]));
        Assert.Equal(["fw-record", "detect", "close", "fw-forget"], Steps.Log);
    }

    [Fact]
    public async Task 확인하지_못하면_사용자의_확인이_있어야_시작한다()
    {
        _rig.Detector.Result = new(OtherServerStatus.Unknown, null, "No link on the adapter");
        Assert.False(await Start());
        Assert.Equal(ErrorCodes.Unverified, Assert.Single(_rig.Errors));
        Assert.True(await Start(Rig.Request(unverified: true)));
        Assert.Contains(NoticeCodes.Unverified, _rig.Notices);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task 연결된_망의_어댑터는_따로_확인받는다(bool dhcp, bool gateway)
    {
        var adapter = Sample.Adapter() with { HasGateway = gateway };
        if (dhcp) adapter = adapter with { Origin = AddressOrigin.Dhcp, Address = IPAddress.Parse("10.0.0.5"), PrefixLength = 24 };
        _rig.Adapters.Set(adapter);
        Assert.False(await Start(Rig.Request(unverified: true)));
        var error = Assert.Single(_rig.ErrorList);
        Assert.Equal(ErrorCodes.ConnectedNetwork, error.Code);
        Assert.Equal([dhcp ? "true" : "false", gateway ? "true" : "false"], error.Args);
        Assert.Empty(Steps.Log);
        Assert.True(await Start(Rig.Request(connected: true)));
    }

    [Fact]
    public async Task 방화벽_안내는_알림으로_낸다()
    {
        _rig.Firewall.Guidance = "sudo ufw allow";
        Assert.True(await Start());
        Assert.Equal("sudo ufw allow", _rig.NoticeList.Single(n => n.Code == NoticeCodes.FirewallManual).Args[0]);
    }

    [Fact]
    public async Task 포트를_다른_프로그램이_쓰면_이름을_알린다()
    {
        Steps.Fail["transport"] = new SocketException((int)SocketError.AddressAlreadyInUse);
        Assert.False(await Start());
        var error = Assert.Single(_rig.ErrorList);
        Assert.Equal((ErrorCodes.PortInUse, "67", "other.exe (PID 42)"), (error.Code, error.Args[0], error.Args[1]));
        AssertCleanStop();
    }

    [Fact]
    public async Task 요청에_응답하고_임대를_알린다()
    {
        Assert.True(await Start());
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Leases.Count == 1);
        Assert.Equal(2, _rig.Transport.Sent.Count);
        Assert.Equal(LeaseEventKind.Granted, _rig.Leases[0].Kind);
        Assert.Equal(Offered, _rig.Leases[0].Lease!.Address);
    }

    [Fact]
    public async Task 깨진_패킷과_송신_오류는_서버를_멈추지_않는다()
    {
        Assert.True(await Start());
        _rig.Transport.Deliver([1, 2, 3]);
        _rig.Transport.FailSends = 1;
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Leases.Count == 1);
        Assert.Contains(NoticeCodes.SendFailed, _rig.Notices);
        Assert.Single(_rig.Transport.Sent);
        Assert.Equal(SessionState.Running, State);
    }

    [Fact]
    public async Task 구독자의_예외는_서버를_멈추지_않는다()
    {
        Session.LeaseChanged += (_, _) => throw new InvalidOperationException("subscriber");
        Assert.True(await Start());
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Transport.Sent.Count == 2);
        Assert.Equal(SessionState.Running, State);
    }

    [Fact]
    public async Task 다른_서버를_지정한_요청이_보이면_응답을_멈추고_복원한다()
    {
        Assert.True(await Start());
        var transport = _rig.Transport;
        transport.Deliver(Rig.Packet(DhcpMessageType.Request, IPAddress.Parse("192.168.100.9"), Offered));
        transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.States[^1] == SessionState.Stopped);
        Assert.Empty(transport.Sent);
        var error = Assert.Single(_rig.ErrorList);
        Assert.Equal((ErrorCodes.OtherServerSeen, "192.168.100.9"), (error.Code, error.Args[0]));
        Assert.Equal(LeaseEventKind.OtherServerSeen, _rig.Leases[0].Kind);
        Assert.Equal(1, Steps.Count("restore"));
        AssertCleanStop();
    }

    [Fact]
    public async Task 수신이_끊기면_중지하고_복원한다()
    {
        Assert.True(await Start());
        _rig.Transport.Break();
        await _rig.Until(() => _rig.States[^1] == SessionState.Stopped);
        Assert.Equal(ErrorCodes.TransportFailed, Assert.Single(_rig.Errors));
        AssertCleanStop();
    }

    [Fact]
    public async Task 링크가_끊겨도_계속_실행하고_주소가_없으면_다시_적용한다()
    {
        Assert.True(await Start());
        _rig.Adapters.Set(Sample.Adapter(up: false));
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.LinkDown), Tick);
        Assert.Equal(1, Steps.Count("apply"));
        _rig.Adapters.Set(Sample.Adapter());
        _rig.Adapters.RaiseChanged(); // 2초를 기다리지 않는다
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.AddressReapplied));
        Assert.Contains(NoticeCodes.LinkUp, _rig.Notices);
        Assert.Equal(2, Steps.Count("apply"));
        Assert.Equal(1, Steps.Count("transport"));
        Assert.Equal(SessionState.Running, State);
    }

    [Fact]
    public async Task 다시_적용할_때_이미_있다면_남아_있는_것으로_본다()
    {
        Assert.True(await Start());
        Steps.Fail["apply"] = new AddressAlreadyPresentException(Server);
        _rig.Adapters.Set(Sample.Adapter());
        await _rig.Until(() => Steps.Count("apply") >= 2, Tick);
        await Session.StopAsync();
        Assert.Equal([new AddedAddress(Server, 24)], _rig.Addresses.Restored!.Addresses);
        Assert.DoesNotContain(NoticeCodes.AddressReapplyFailed, _rig.Notices);
    }

    [Fact]
    public async Task 다시_적용에_실패하면_한_번_알리고_계속_시도한다()
    {
        Assert.True(await Start());
        Steps.Fail["apply"] = new IOException("boom");
        _rig.Adapters.Set(Sample.Adapter());
        await _rig.Until(() => Steps.Count("apply") >= 4, Tick);
        Assert.Equal(1, _rig.Notices.Count(n => n == NoticeCodes.AddressReapplyFailed));
        Assert.Equal(SessionState.Running, State);
    }

    [Fact]
    public async Task 사용자의_고정_IP는_사라져도_다시_넣지_않는다()
    {
        _rig.Adapters.Set(Sample.Adapter(address: Server));
        Assert.True(await Start());
        _rig.Adapters.Set(Sample.Adapter());
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.AddressMissing), Tick);
        Assert.Equal(0, Steps.Count("apply"));
    }

    [Fact]
    public async Task 대표_주소가_달라도_서버_주소가_있으면_다시_적용하지_않는다()
    {
        Assert.True(await Start());
        _rig.Adapters.Set(Sample.Adapter(address: IPAddress.Parse("10.0.0.5"), index: 9) with { Addresses = [Server] });
        await _rig.Until(() => _rig.Transports.Count == 2, Tick);
        Assert.Equal(1, Steps.Count("apply"));
    }

    [Fact]
    public async Task 인터페이스_번호가_바뀌면_송수신을_새로_만든다()
    {
        Assert.True(await Start());
        var old = _rig.Transport;
        _rig.Adapters.Set(Sample.Adapter(address: Server, index: 9));
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.TransportRecreated), Tick);
        Assert.True(old.Disposed);
        Assert.True(_rig.Probes[0].Disposed);
        Assert.Equal(9, _rig.Transport.Index);
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Leases.Count == 1);
    }

    [Fact]
    public async Task 송수신_재생성에_실패하면_다음에_다시_한다()
    {
        Assert.True(await Start());
        Steps.Fail["transport"] = new SocketException((int)SocketError.NetworkDown);
        _rig.Adapters.Set(Sample.Adapter(address: Server, index: 9));
        await _rig.Until(() => Steps.Count("transport") >= 3, Tick);
        Assert.Equal(1, _rig.Notices.Count(n => n == NoticeCodes.TransportRecreateFailed));
        Steps.Fail.Clear();
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.TransportRecreated), Tick);
        Assert.Equal(SessionState.Running, State);
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 예약은_동작_중에_바꾸고_잘못된_것은_거부한다()
    {
        var reserved = IPAddress.Parse("192.168.100.50");
        Assert.True(await Start());
        Assert.False(await Session.SetReservationsAsync(new Dictionary<MacAddress, IPAddress> { [Rig.Device] = Server }));
        Assert.True(await Session.SetReservationsAsync(new Dictionary<MacAddress, IPAddress> { [Rig.Device] = reserved }));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.Transport.Sent.Count == 1);
        Assert.True(DhcpMessage.TryParse(_rig.Transport.Sent[0].Data, out var offer));
        Assert.Equal(reserved, offer!.YiAddr);
        Assert.Equal(ErrorCodes.ConfigInvalid, Assert.Single(_rig.Errors));
    }

    [Fact]
    public async Task Dispose는_진행_중인_복원을_기다린다()
    {
        _rig.Store.Saved = Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId, null, "192.168.100.1");
        Steps.HangAt = "close";
        using var release = new CancellationTokenSource();
        var firewall = new SlowFirewall(release.Token);
        var session = new ServerManager(_rig.Dependencies() with { Firewall = firewall });
        var restore = session.RestoreAsync();
        await firewall.Entered.Task;
        var dispose = session.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(dispose.IsCompleted);
        release.Cancel();
        await dispose;
        Assert.True(await restore);
    }

    private sealed class SlowFirewall(CancellationToken release) : IFirewall
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c) => Task.FromResult<string?>(null);
        public Task CloseAsync(string adapterId, CancellationToken c) => Task.CompletedTask;
        public Task<string?> OpenTimeServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c) => Task.FromResult<string?>(null);
        public Task CloseTimeServerAsync(string adapterId, CancellationToken c) => Task.CompletedTask;
        public Task<string?> OpenTftpServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c) => Task.FromResult<string?>(null);
        public Task CloseTftpServerAsync(string adapterId, CancellationToken c) => Task.CompletedTask;
        public async Task CleanAsync(IReadOnlyList<string> adapterIds, CancellationToken c)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, release).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Fact]
    public async Task Dispose는_복원하고_어댑터_조회를_닫는다()
    {
        Assert.True(await Start());
        await Session.DisposeAsync();
        AssertCleanStop();
        Assert.True(_rig.Adapters.Disposed);
        Assert.False(await Start());
    }

    private DhcpActivityKind[] Kinds => _rig.Activity.Select(a => a.Kind).ToArray();

    [Fact]
    public async Task 요청을_받고_OFFER를_보낸_것을_알린다()
    {
        Assert.True(await Start());
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Leases.Count == 1);
        Assert.Equal([DhcpActivityKind.Discover, DhcpActivityKind.Offer, DhcpActivityKind.Request], Kinds);
        Assert.All(_rig.Activity, a => Assert.Equal(Rig.Device, a.Mac));
    }

    [Fact]
    public async Task 보내지_못한_OFFER는_알리지_않는다()
    {
        Assert.True(await Start());
        _rig.Transport.FailSends = 1;
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.SendFailed));
        Assert.Equal([DhcpActivityKind.Discover], Kinds);
    }

    [Fact]
    public async Task 요청이_쏟아져도_알림은_제한하고_링크가_끊기면_다시_알린다()
    {
        Assert.True(await Start());
        for (var i = 0; i < 50; i++) _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover, xid: (uint)i));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Leases.Count == 1);
        Assert.Equal(51, _rig.Transport.Sent.Count);
        Assert.Equal([DhcpActivityKind.Discover, DhcpActivityKind.Offer, DhcpActivityKind.Request], Kinds);

        var up = _rig.Adapters.GetAdapters()[0];
        _rig.Adapters.Set(up with { IsUp = false });
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.LinkDown), Tick);
        _rig.Adapters.Set(up);
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.LinkUp), Tick);
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.Activity.Count == 5);
    }

    [Fact]
    public async Task 주소가_없다는_알림도_제한한다()
    {
        var request = Rig.Request();
        var one = request.Config.PoolFirst;
        // 범위의 주소 하나를 다른 장비가 가지고 있다
        var held = new Lease(new MacAddress(0x020000000001), one, null, _rig.Time.GetUtcNow(), _rig.Time.GetUtcNow().AddHours(1));
        Assert.True(await Start(request with { Config = request.Config with { PoolLast = one }, KnownLeases = [held] }));
        for (var i = 0; i < 20; i++) _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover, xid: (uint)i));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Release));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Server, Offered));
        await _rig.Until(() => _rig.Transport.Sent.Count == 1); // 마지막 REQUEST의 NAK
        Assert.Equal(LeaseEventKind.PoolExhausted, Assert.Single(_rig.Leases).Kind);
    }
}
