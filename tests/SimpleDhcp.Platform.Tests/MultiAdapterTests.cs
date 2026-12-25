using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>어댑터 여러 개를 묶는 관리자(설계 15장).</summary>
public sealed class MultiAdapterTests : IAsyncLifetime
{
    private const string A = Sample.WinId, B = "{22222222-2222-3333-4444-555555555555}",
        Gone = "{99999999-2222-3333-4444-555555555555}";
    private static readonly IPAddress ServerA = IPAddress.Parse("192.168.100.1"), ServerB = IPAddress.Parse("192.168.101.1");
    private static readonly AdapterInfo AdapterA = Sample.Adapter(A) with { Name = "LAN A" };
    private static readonly AdapterInfo AdapterB = Sample.Adapter(B, index: 8) with { Name = "LAN B", Mac = new MacAddress(0x020000000002) };

    private readonly Rig _rig = new();

    public MultiAdapterTests() => _rig.Adapters.Set(AdapterA, AdapterB);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private ServerManager Manager => _rig.Session;
    private Steps Steps => _rig.Steps;
    private SessionState StateOf(string id) => Manager.GetState(id);

    private static SessionRequest RequestA() => Rig.Request() with { AdapterId = A };
    private static SessionRequest RequestB() => Rig.Request(server: "192.168.101.1") with { AdapterId = B };

    private async Task StartBoth()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.True(await Manager.StartAsync(RequestB()));
    }

    private static SavedAddress Saved(string id, string name, string address)
        => Sample.Saved(AddressMethod.WindowsTemporary, id, null, address) with { AdapterName = name };

    private SessionError[] ErrorsOf(string? id) => _rig.Of<SessionError>(id);

    [Fact]
    public async Task 두_어댑터가_함께_동작하고_잠금과_복원_항목은_하나씩이다()
    {
        await StartBoth();
        Assert.Equal((SessionState.Running, SessionState.Running), (StateOf(A), StateOf(B)));
        Assert.Equal(new Dictionary<string, SessionState> { [A] = SessionState.Running, [B] = SessionState.Running }, Manager.States);
        Assert.Equal([A, B], _rig.Store.Entries.Select(e => e.AdapterId));
        Assert.Equal(1, _rig.Store.Locks);
        Assert.Equal([SessionState.Checking, SessionState.Starting, SessionState.Running], _rig.Of<SessionState>(B));

        await Manager.StopAsync(A);
        Assert.Equal((SessionState.Stopped, SessionState.Running), (StateOf(A), StateOf(B)));
        Assert.Equal([B], _rig.Store.Entries.Select(e => e.AdapterId));
        Assert.True(_rig.Store.Locked);
        Assert.Equal((1, 0), (Steps.CountFor("close", A), Steps.CountFor("close", B)));
        Assert.False(_rig.Latest[B].Disposed);

        await Manager.StopAsync(B);
        Assert.Empty(_rig.Store.Entries);
        Assert.False(_rig.Store.Locked);
        Assert.Empty(Manager.States);
    }

    [Fact]
    public async Task 부여와_활동과_알림은_어댑터_ID가_붙는다()
    {
        await StartBoth();
        _rig.Latest[B].Deliver(Rig.Packet(DhcpMessageType.Request, ServerB, IPAddress.Parse("192.168.101.100")));
        await _rig.Until(() => _rig.Of<LeaseEvent>(B).Length == 1);
        Assert.Empty(_rig.Of<LeaseEvent>(A));
        Assert.NotEmpty(_rig.Of<DhcpActivity>(B));
        Assert.Empty(_rig.Of<DhcpActivity>(A));
    }

    [Theory]
    [InlineData("detect")]
    [InlineData("apply")]
    [InlineData("open")]
    public async Task 하나의_시작_실패는_다른_어댑터를_건드리지_않는다(string step)
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        Steps.Fail[$"{step}:{B}"] = new IOException("boom");
        Assert.False(await Manager.StartAsync(RequestB()));
        Assert.Equal((SessionState.Running, SessionState.Stopped), (StateOf(A), StateOf(B)));
        Assert.NotEmpty(ErrorsOf(B));
        Assert.Empty(ErrorsOf(A));
        Assert.Equal((0, 0), (Steps.CountFor("restore", A), Steps.CountFor("close", A)));
        Assert.False(_rig.Latest[A].Disposed);
        Assert.Equal([A], _rig.Store.Entries.Select(e => e.AdapterId));
        Assert.True(_rig.Store.Locked);
    }

    [Fact]
    public async Task 하나의_고장은_다른_어댑터를_멈추지_않는다()
    {
        await StartBoth();
        _rig.Latest[B].Break();
        await _rig.Until(() => StateOf(B) == SessionState.Stopped);
        Assert.Equal(ErrorCodes.TransportFailed, Assert.Single(ErrorsOf(B)).Code);
        Assert.Equal(SessionState.Running, StateOf(A));
        Assert.Equal([A], _rig.Store.Entries.Select(e => e.AdapterId));
    }

    [Fact]
    public async Task 같은_어댑터는_두_번_시작하지_않는다()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.False(await Manager.StartAsync(RequestA()));
        Assert.Equal(ErrorCodes.AlreadyRunning, Assert.Single(ErrorsOf(A)).Code);
        Assert.Equal(SessionState.Running, StateOf(A));
        Assert.Equal(1, Steps.Count("apply"));
    }

    [Theory]
    [InlineData("192.168.100.2", 24)]
    [InlineData("192.168.100.1", 24)]
    [InlineData("192.168.101.1", 16)]
    public async Task 대역이_겹치면_거부한다(string server, int prefix)
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.False(await Manager.StartAsync(Rig.Request(server: server, prefix: prefix) with { AdapterId = B }));
        var error = Assert.Single(ErrorsOf(B));
        Assert.Equal(ErrorCodes.SubnetOverlap, error.Code);
        Assert.Equal(["LAN A", "192.168.100.1/24"], error.Args);
        Assert.Equal((0, 0), (Steps.CountFor("apply", B), Steps.CountFor("detect", B)));
        Assert.Equal(SessionState.Running, StateOf(A));
    }

    [Fact]
    public async Task 다른_대역의_예약이_있어도_겹침을_검사한다()
    {
        var elsewhere = IPAddress.Parse("10.1.1.1");
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.False(await Manager.StartAsync(WithReservation(Rig.Request() with { AdapterId = B }, elsewhere)));
        Assert.Equal(ErrorCodes.SubnetOverlap, Assert.Single(ErrorsOf(B)).Code);
    }

    [Fact]
    public async Task 앞의_것을_멈추면_같은_대역을_쓸_수_있다()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        await Manager.StopAsync(A);
        Assert.True(await Manager.StartAsync(Rig.Request() with { AdapterId = B }));
    }

    [Fact]
    public async Task 동시에_켜는_어댑터는_16개까지다()
    {
        var adapters = Enumerable.Range(0, 17).Select(i => Sample.Adapter($"eth{i}", index: 20 + i)).ToArray();
        _rig.Adapters.Set(adapters);
        for (var i = 0; i < 16; i++)
            Assert.True(await Manager.StartAsync(Rig.Request(server: $"10.0.{i}.1") with { AdapterId = $"eth{i}" }));
        Assert.False(await Manager.StartAsync(Rig.Request(server: "10.0.16.1") with { AdapterId = "eth16" }));
        var error = Assert.Single(ErrorsOf("eth16"));
        Assert.Equal((ErrorCodes.TooManyAdapters, "16"), (error.Code, error.Args[0]));
        await Manager.StopAsync();
        Assert.Empty(_rig.Store.Entries);
    }

    [Fact]
    public async Task 시작은_하나씩_차례로_한다()
    {
        var gate = Steps.Gates[$"open:{A}"] = new TaskCompletionSource();
        var first = Manager.StartAsync(RequestA());
        var second = Manager.StartAsync(RequestB());
        await _rig.Until(() => Steps.CountFor("open", A) == 1 && StateOf(B) == SessionState.Checking);
        await Task.Delay(50);
        Assert.Equal(0, Steps.CountFor("detect", B));
        gate.SetResult();
        Assert.True(await first);
        Assert.True(await second);
    }

    [Fact]
    public async Task 차례를_기다리던_시작은_중지하면_아무것도_하지_않는다()
    {
        var gate = Steps.Gates[$"open:{A}"] = new TaskCompletionSource();
        var first = Manager.StartAsync(RequestA());
        var second = Manager.StartAsync(RequestB());
        await _rig.Until(() => Steps.CountFor("open", A) == 1);
        await Manager.StopAsync(B).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await second);
        Assert.Equal(SessionState.Stopped, StateOf(B));
        gate.SetResult();
        Assert.True(await first);
        Assert.Equal(0, Steps.CountFor("detect", B));
        Assert.Empty(ErrorsOf(B));
        Assert.True(_rig.Store.Locked);
    }

    [Fact]
    public async Task 앞의_시작을_중지하면_기다리던_시작이_이어진다()
    {
        Steps.Gates[$"open:{A}"] = new TaskCompletionSource();
        var first = Manager.StartAsync(RequestA());
        var second = Manager.StartAsync(RequestB());
        await _rig.Until(() => Steps.CountFor("open", A) == 1);
        await Manager.StopAsync(A).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await first);
        Assert.True(await second);
        Assert.Equal([B], _rig.Store.Entries.Select(e => e.AdapterId));
    }

    [Fact]
    public async Task 전체_중지는_느린_어댑터를_기다리지_않고_나머지를_되돌린다()
    {
        await StartBoth();
        var gate = Steps.Gates[$"restore:{A}"] = new TaskCompletionSource();
        var stop = Manager.StopAsync();
        await _rig.Until(() => StateOf(B) == SessionState.Stopped);
        Assert.False(stop.IsCompleted);
        Assert.Equal([A], _rig.Store.Entries.Select(e => e.AdapterId));
        gate.SetResult();
        await stop;
        Assert.Empty(_rig.Store.Entries);
        Assert.False(_rig.Store.Locked);
    }

    [Fact]
    public async Task 한_어댑터의_복원이_실패해도_나머지는_되돌린다()
    {
        await StartBoth();
        Steps.Fail[$"restore:{A}"] = new IOException("boom");
        await Manager.DisposeAsync();
        Assert.Equal((SessionState.Faulted, SessionState.Stopped), (StateOf(A), StateOf(B)));
        Assert.Equal(ErrorCodes.RestoreFailed, Assert.Single(ErrorsOf(A)).Code);
        Assert.Equal([A], _rig.Store.Entries.Select(e => e.AdapterId));
        Assert.True(_rig.Adapters.Disposed);
        Assert.False(_rig.Store.Locked);
    }

    [Fact]
    public async Task 복원에_실패한_어댑터는_다시_시작할_때_자기_항목만_먼저_되돌린다()
    {
        await StartBoth();
        Steps.Fail[$"restore:{B}"] = new IOException("boom");
        await Manager.StopAsync(B);
        Assert.Equal(SessionState.Faulted, StateOf(B));
        Steps.Fail.Clear();
        _rig.Adapters.Set(AdapterA, AdapterB);
        Assert.True(await Manager.StartAsync(RequestB()));
        Assert.Equal(2, Steps.CountFor("restore", B));
        // 동작 중인 어댑터의 항목은 남은 것이 아니다
        Assert.Equal(0, Steps.CountFor("restore", A));
        Assert.Equal(B, _rig.Of<SessionNotice>(B).Count(n => n.Code == NoticeCodes.RestoredLeftover) == 1 ? B : "");
        Assert.Equal([A, B], _rig.Store.Entries.Select(e => e.AdapterId));
    }

    [Fact]
    public async Task 강제_종료_뒤_남은_항목을_첫_시작에서_모두_되돌린다()
    {
        _rig.Store.Seed(Saved(A, "LAN A", "192.168.100.1"), Saved(B, "LAN B", "192.168.101.1"));
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.Equal((1, 1), (Steps.CountFor("restore", A), Steps.CountFor("restore", B)));
        Assert.Equal("LAN B", Assert.Single(_rig.Of<SessionNotice>(B)).Args[0]);
        Assert.Equal([A], _rig.Store.Entries.Select(e => e.AdapterId));
    }

    [Fact]
    public async Task 자기_항목을_되돌려도_시작_중의_상태는_흔들리지_않는다()
    {
        _rig.Store.Seed(Saved(A, "LAN A", "192.168.100.1"));
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.Equal([SessionState.Checking, SessionState.Starting, SessionState.Running], _rig.Of<SessionState>(A));
    }

    [Fact]
    public async Task 남의_어댑터의_남은_항목이_실패해도_시작하고_나머지를_되돌린다()
    {
        _rig.Store.Seed(Saved(Gone, "USB LAN", "192.168.5.1"), Saved(B, "LAN B", "192.168.101.1"));
        Steps.Fail[$"restore:{Gone}"] = new IOException("boom");
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.Equal(ErrorCodes.RestoreFailed, Assert.Single(ErrorsOf(Gone)).Code);
        Assert.Equal((SessionState.Faulted, SessionState.Running), (StateOf(Gone), StateOf(A)));
        Assert.Equal(1, Steps.CountFor("restore", B));
        Assert.Equal([Gone, A], _rig.Store.Entries.Select(e => e.AdapterId));
        // 둘째 시작은 남의 항목을 다시 건드리지 않는다
        Assert.True(await Manager.StartAsync(RequestB()));
        Assert.Equal(1, Steps.CountFor("restore", Gone));
    }

    [Fact]
    public async Task 복원_명령은_실패한_것을_남기고_나머지를_되돌린다()
    {
        _rig.Store.Seed(Saved(Gone, "USB LAN", "192.168.5.1"), Saved(B, "LAN B", "192.168.101.1"));
        Steps.Fail[$"restore:{Gone}"] = new IOException("boom");
        Assert.False(await Manager.RestoreAsync());
        Assert.Equal([Gone], _rig.Store.Entries.Select(e => e.AdapterId));
        Assert.Equal(SessionState.Faulted, StateOf(Gone));
        Assert.Equal(NoticeCodes.Restored, Assert.Single(_rig.Of<SessionNotice>(B)).Code);
        Steps.Fail.Clear();
        Assert.True(await Manager.RestoreAsync());
        Assert.Equal(SessionState.Stopped, StateOf(Gone));
        Assert.Empty(_rig.Store.Entries);
        Assert.False(_rig.Store.Locked);
    }

    [Fact]
    public async Task 방화벽_정리는_처음에_한_번만_하고_목록은_복원_항목과_어댑터다()
    {
        _rig.Store.Seed(Saved(Gone, "USB LAN", "192.168.5.1"));
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.True(await Manager.StartAsync(RequestB()));
        await Manager.StopAsync();
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.Equal(new[] { A, B, Gone }.Order(), Assert.Single(_rig.Firewall.Cleaned).Order());
    }

    [Fact]
    public async Task 정리에_실패해도_시작은_한다()
    {
        Steps.Fail["clean"] = new IOException("boom");
        Assert.True(await Manager.StartAsync(RequestA()));
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 다른_프로세스가_동작_중이면_시작하지_않는다()
    {
        _rig.Store.LockTaken = true;
        Assert.False(await Manager.StartAsync(RequestA()));
        Assert.Equal(ErrorCodes.AnotherInstance, Assert.Single(ErrorsOf(A)).Code);
        Assert.Empty(_rig.Firewall.Cleaned);
        _rig.Store.LockTaken = false;
        Assert.True(await Manager.StartAsync(RequestA()));
    }

    // ---- 같은 망 ----

    [Fact]
    public async Task 둘째의_검사_요청이_첫째에_보이면_시작하지_않는다()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        // 재전송까지 두 번 보인다
        _rig.Detector.OnSend = (a, xid) => { if (a.Id == B) { _rig.Latest[A].See(xid); _rig.Latest[A].See(xid); } };
        Assert.False(await Manager.StartAsync(RequestB()));
        var error = Assert.Single(ErrorsOf(B));
        Assert.Equal(ErrorCodes.SameNetwork, error.Code);
        Assert.Equal(["LAN A"], error.Args);
        Assert.Equal((0, 0), (Steps.CountFor("apply", B), Steps.CountFor("open", B)));
        Assert.Equal((SessionState.Running, SessionState.Stopped), (StateOf(A), StateOf(B)));
    }

    [Fact]
    public async Task 같은_망이면_다른_서버_응답보다_먼저_알린다()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        _rig.Detector.Result = new(OtherServerStatus.Found, ServerA, null);
        _rig.Detector.OnSend = (_, xid) => _rig.Latest[A].See(xid);
        Assert.False(await Manager.StartAsync(RequestB()));
        Assert.Equal(ErrorCodes.SameNetwork, Assert.Single(ErrorsOf(B)).Code);
    }

    [Fact]
    public async Task 검사가_끝난_뒤에_늦게_도착해도_되돌리고_거부한다()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        var gate = Steps.Gates[$"open:{B}"] = new TaskCompletionSource();
        var start = Manager.StartAsync(RequestB());
        await _rig.Until(() => Steps.CountFor("open", B) == 1);
        _rig.Latest[A].See(_rig.Detector.Xids[B]);
        gate.SetResult();
        Assert.False(await start);
        Assert.Equal(ErrorCodes.SameNetwork, Assert.Single(ErrorsOf(B)).Code);
        Assert.Equal((1, 1), (Steps.CountFor("restore", B), Steps.CountFor("close", B)));
        Assert.True(_rig.Latest[B].Disposed);
        Assert.Equal([A], _rig.Store.Entries.Select(e => e.AdapterId));
        Assert.Equal(SessionState.Running, StateOf(A));
    }

    [Fact]
    public async Task 다른_xid의_요청은_같은_망으로_보지_않는다()
    {
        Assert.True(await Manager.StartAsync(RequestA()));
        _rig.Detector.OnSend = (_, xid) => _rig.Latest[A].See(xid + 1);
        Assert.True(await Manager.StartAsync(RequestB()));
        Assert.NotEqual(_rig.Detector.Xids[A], _rig.Detector.Xids[B]);
    }

    // ---- 예약과 장비 이동 ----

    private async Task<IPAddress> Offer(string id, int count = 1)
    {
        var transport = _rig.Latest[id];
        transport.Deliver(Rig.Packet(DhcpMessageType.Discover, xid: (uint)count));
        await _rig.Until(() => transport.Sent.Count == count);
        Assert.True(DhcpMessage.TryParse(transport.Sent[^1].Data, out var offer));
        return offer!.YiAddr;
    }

    private static SessionRequest WithReservation(SessionRequest request, IPAddress address)
        => request with { Config = request.Config with { Reservations = new Dictionary<MacAddress, IPAddress> { [Rig.Device] = address } } };

    [Fact]
    public async Task 예약은_대역이_맞는_어댑터에만_적용한다()
    {
        var reserved = IPAddress.Parse("192.168.101.50");
        Assert.True(await Manager.StartAsync(WithReservation(RequestA(), reserved)));
        Assert.True(await Manager.StartAsync(WithReservation(RequestB(), reserved)));
        Assert.Empty(_rig.Errors);
        Assert.Equal(IPAddress.Parse("192.168.100.100"), await Offer(A));
        Assert.Equal(reserved, await Offer(B));

        var moved = IPAddress.Parse("192.168.100.60");
        Assert.True(await Manager.SetReservationsAsync(new Dictionary<MacAddress, IPAddress>
        {
            [Rig.Device] = moved, [new MacAddress(0x020000000077)] = IPAddress.Parse("10.9.9.9"),
        }));
        Assert.Equal(moved, await Offer(A, 2));
        Assert.False(await Manager.SetReservationsAsync(new Dictionary<MacAddress, IPAddress> { [Rig.Device] = ServerB }));
        Assert.Equal(ErrorCodes.ConfigInvalid, Assert.Single(ErrorsOf(B)).Code);
    }

    [Fact]
    public async Task 장비가_어댑터를_옮기면_그_대역의_새_IP를_준다()
    {
        var old = IPAddress.Parse("192.168.100.100");
        var lease = new Lease(Rig.Device, old, "dev", _rig.Time.GetUtcNow(), _rig.Time.GetUtcNow().AddHours(1));
        Assert.True(await Manager.StartAsync(RequestA() with { KnownLeases = [lease] }));
        Assert.True(await Manager.StartAsync(RequestB() with { KnownLeases = [lease] }));
        // 옮긴 장비는 쓰던 주소를 다시 달라고 한다
        _rig.Latest[B].Deliver(Rig.Packet(DhcpMessageType.Request, null, old));
        await _rig.Until(() => _rig.Latest[B].Sent.Count == 1);
        Assert.True(DhcpMessage.TryParse(_rig.Latest[B].Sent[0].Data, out var nak));
        Assert.Equal(DhcpMessageType.Nak, nak!.Type);
        Assert.Equal(IPAddress.Parse("192.168.101.100"), await Offer(B, 2));
        Assert.Equal(SessionState.Running, StateOf(A));
    }
}

public class NetworkProbesTests
{
    [Fact]
    public void 다른_어댑터에서_본_xid만_남긴다()
    {
        var probes = new NetworkProbes();
        using var watch = probes.Begin("a");
        using var other = probes.Begin("b");
        Assert.NotEqual(watch.Xid, other.Xid);
        probes.Seen(watch.Xid, "a", "자기");
        Assert.Null(watch.SeenOn);
        probes.Seen(watch.Xid, "c", "LAN C");
        probes.Seen(watch.Xid, "d", "LAN D");
        Assert.Equal(("LAN C", (string?)null), (watch.SeenOn, other.SeenOn));
    }
}
