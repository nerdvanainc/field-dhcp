using System.Buffers.Binary;
using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>시간 서버(설계 14장). 서비스, 방화벽, 소켓은 모두 가짜다.</summary>
public sealed class TimeServerTests : IAsyncLifetime
{
    private const string A = Sample.WinId, B = "{22222222-2222-3333-4444-555555555555}";
    private static readonly IPAddress ServerA = IPAddress.Parse("192.168.100.1");
    private static readonly IPEndPoint Client = new(IPAddress.Parse("192.168.100.100"), 40000);

    private readonly Rig _rig = new();

    public TimeServerTests() => _rig.Adapters.Set(Sample.Adapter(A) with { Name = "LAN A" },
        Sample.Adapter(B, index: 8) with { Name = "LAN B", Mac = new MacAddress(0x020000000002) });

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private ServerManager Manager => _rig.Session;
    private Steps Steps => _rig.Steps;

    private static SessionRequest Request(string id = A, string server = "192.168.100.1", bool timeServer = true)
    {
        var request = Rig.Request(server: server) with { AdapterId = id };
        return request with { Config = request.Config with { TimeServer = timeServer } };
    }

    private static SessionRequest RequestB() => Request(B, "192.168.101.1");

    private static byte[] NtpRequest()
    {
        var data = new byte[48];
        data[0] = 4 << 3 | 3;
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(40), 42);
        return data;
    }

    private async Task<DhcpMessage> Offer(string adapterId = A)
    {
        var transport = _rig.Latest[adapterId];
        int before;
        lock (transport.Sent) before = transport.Sent.Count;
        transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => { lock (transport.Sent) return transport.Sent.Count > before; });
        Assert.True(DhcpMessage.TryParse(transport.Sent[^1].Data, out var reply));
        return reply!;
    }

    private async Task<bool> Offers42(string adapterId = A) => (await Offer(adapterId)).Options.ContainsKey(42);

    private int At(string step) => Steps.Log.ToList().IndexOf(step);

    [Fact]
    public async Task 끈_상태에서는_서비스와_123번을_건드리지_않는다()
    {
        Assert.True(await Manager.StartAsync(Request(timeServer: false)));
        Assert.Equal((0, 0, 0), (Steps.Count("time-query"), Steps.Count("time-stop"), Steps.Count("ntp")));
        Assert.Equal(0, Steps.CountFor("open-time", A));
        Assert.False(await Offers42());
        await Manager.StopAsync();
        Assert.Equal((0, 0), (Steps.Count("time-start"), Steps.Count("close-time")));
    }

    [Fact]
    public async Task 켜면_기록한_뒤_멈추고_끝나면_다시_시작한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(At("save-time") < At("time-stop"));
        Assert.True(At("time-stop") < At("ntp"));
        Assert.True(_rig.Store.TimeServiceStopped);
        Assert.False(_rig.TimeService.Running);
        Assert.Equal(1, Steps.CountFor("open-time", A));
        Assert.Equal((IPAddress.Parse("192.168.100.1"), 24), _rig.Firewall.TimeScope[A]);
        Assert.Equal(NoticeCodes.TimeServiceStopped, Assert.Single(_rig.Notices));
        Assert.Equal(ServerA.GetAddressBytes(), (await Offer()).Options[42]);

        await Manager.StopAsync();
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.TimeServiceStopped);
        Assert.False(_rig.Store.Exists);
        Assert.Equal((1, 1), (Steps.CountFor("close-time", A), Steps.Count("time-start")));
        Assert.True(At("ntp-dispose") < At("time-start"));
        Assert.Equal([NoticeCodes.TimeServiceStopped, NoticeCodes.TimeServiceRestarted], _rig.Notices);
        Assert.Empty(_rig.Errors);
        Assert.Equal(SessionState.Stopped, Manager.GetState(A));
    }

    [Fact]
    public async Task 원래_꺼져_있던_서비스는_시작하지_않고_알리지도_않는다()
    {
        _rig.TimeService.Running = false;
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(await Offers42());
        await Manager.StopAsync();
        Assert.Equal((0, 0, 0), (Steps.Count("time-stop"), Steps.Count("time-start"), Steps.Count("save-time")));
        Assert.Empty(_rig.Notices);
        Assert.False(_rig.TimeService.Running);
    }

    [Theory]
    [InlineData("time-stop")]
    [InlineData("time-query")]
    [InlineData("save-time")]
    public async Task 서비스를_멈추지_못해도_DHCP는_동작한다(string step)
    {
        Steps.Fail[step] = new IOException("boom");
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Equal(SessionState.Running, Manager.GetState(A));
        Assert.False(await Offers42());
        Assert.Equal(ErrorCodes.TimeServiceStopFailed, Assert.Single(_rig.Errors));
        Assert.Equal((0, 0), (Steps.Count("ntp"), Steps.CountFor("open-time", A)));
        Assert.Empty(_rig.Notices);
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.TimeServiceStopped);
    }

    [Fact]
    public async Task 멈춤이_끝나지_않으면_다시_시작해_두고_시간_서버만_끈다()
    {
        _rig.TimeService.StopsButTimesOut = true;
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Equal(ErrorCodes.TimeServiceStopFailed, Assert.Single(_rig.Errors));
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.TimeServiceStopped);
        Assert.Empty(_rig.Notices);
    }

    [Theory]
    [InlineData(SocketError.AddressAlreadyInUse)]
    [InlineData(SocketError.AccessDenied)]
    public async Task 포트를_열지_못하면_서비스를_바로_다시_시작한다(SocketError error)
    {
        Steps.Fail["ntp"] = new SocketException((int)error);
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.TimeServiceStopped);
        var failure = Assert.Single(_rig.ErrorList);
        Assert.Equal((ErrorCodes.TimePortInUse, "other.exe (PID 42)"), (failure.Code, failure.Args[0]));
        Assert.Equal([NoticeCodes.TimeServiceStopped, NoticeCodes.TimeServiceRestarted], _rig.Notices);
        Assert.Equal(1, Steps.CountFor("close-time", A));
        Assert.False(await Offers42());
        Assert.Equal(SessionState.Running, Manager.GetState(A));
        await Manager.StopAsync();
        Assert.Equal(1, Steps.Count("time-start"));
    }

    [Fact]
    public async Task 서비스가_포트를_늦게_놓으면_다시_시도해_연다()
    {
        _rig.NtpBusy = 2;
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Equal(3, Steps.Count("ntp"));
        Assert.True(await Offers42());
        Assert.Empty(_rig.Errors);
        Assert.False(_rig.TimeService.Running);
    }

    [Fact]
    public async Task 중지하는_중의_서비스_중지_실패는_시작_실패로_알리지_않는다()
    {
        Steps.Gates["time-stop"] = new TaskCompletionSource();
        var start = Manager.StartAsync(Request());
        await _rig.Until(() => Steps.Count("time-stop") == 1);
        var stop = Manager.StopAsync();
        Steps.Gates["time-stop"].SetException(new IOException("boom"));
        await stop;
        Assert.False(await start);
        Assert.DoesNotContain(ErrorCodes.StartFailed, _rig.Errors);
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.Exists);
    }

    [Fact]
    public async Task 방화벽_실패는_시간_서버만_끈다()
    {
        Steps.Fail[$"open-time:{A}"] = new IOException("boom");
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Equal(ErrorCodes.TimeFirewallFailed, Assert.Single(_rig.Errors));
        Assert.True(_rig.TimeService.Running);
        Assert.Equal((0, 1), (Steps.Count("ntp"), Steps.CountFor("close-time", A)));
        Assert.False(await Offers42());
    }

    [Fact]
    public async Task 어댑터가_여러_개면_처음에_멈추고_마지막에_시작한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(await Manager.StartAsync(RequestB()));
        Assert.Equal(1, Steps.Count("time-stop"));
        Assert.True(await Offers42(B));
        Assert.Equal([NoticeCodes.TimeServiceStopped], _rig.Notices);
        await Manager.StopAsync(A);
        Assert.Equal(0, Steps.Count("time-start"));
        Assert.True(_rig.Store.TimeServiceStopped);
        await Manager.StopAsync(B);
        Assert.Equal(1, Steps.Count("time-start"));
        Assert.False(_rig.Store.Exists);
    }

    [Fact]
    public async Task 전체_중지는_한_번만_다시_시작한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(await Manager.StartAsync(RequestB()));
        await Manager.StopAsync();
        Assert.Equal(1, Steps.Count("time-start"));
        Assert.True(_rig.TimeService.Running);
    }

    [Fact]
    public async Task 한_어댑터의_실패는_다른_어댑터의_시간_서버를_두고_간다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Steps.Fail[$"open-time:{B}"] = new IOException("boom");
        Assert.True(await Manager.StartAsync(RequestB()));
        Assert.Equal(0, Steps.Count("time-start"));
        Assert.False(_rig.TimeService.Running);
        Assert.True(await Offers42(A));
        Assert.False(await Offers42(B));
    }

    [Fact]
    public async Task 시간_서버를_켠_어댑터가_끝나면_DHCP만_쓰는_어댑터가_남아도_다시_시작한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(await Manager.StartAsync(RequestB() with { Config = RequestB().Config with { TimeServer = false } }));
        await Manager.StopAsync(A);
        Assert.True(_rig.TimeService.Running);
    }

    [Fact]
    public async Task 시작이_취소되면_서비스를_되돌린다()
    {
        Steps.Gates["open-time"] = new TaskCompletionSource();
        var start = Manager.StartAsync(Request());
        await _rig.Until(() => Steps.CountFor("open-time", A) == 1);
        await Manager.StopAsync();
        Assert.False(await start);
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.Exists);
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task DHCP_시작이_실패하면_서비스를_건드리지_않는다()
    {
        Steps.Fail["transport"] = new SocketException((int)SocketError.AddressAlreadyInUse);
        Assert.False(await Manager.StartAsync(Request()));
        Assert.Equal(0, Steps.Count("time-stop"));
    }

    [Fact]
    public async Task 다시_시작하지_못하면_알리고_기록을_남긴다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Steps.Fail["time-start"] = new IOException("boom");
        await Manager.StopAsync();
        Assert.Equal(ErrorCodes.TimeServiceStartFailed, Assert.Single(_rig.Errors));
        Assert.True(_rig.Store.TimeServiceStopped);
        Assert.Equal(SessionState.Faulted, Manager.GetState(A));
        Assert.DoesNotContain(NoticeCodes.TimeServiceRestarted, _rig.Notices);

        // [복원]으로 다시 시도한다
        Assert.False(await Manager.RestoreAsync());
        Assert.Equal(SessionState.Faulted, Manager.GetState(A));
        Steps.Fail.Remove("time-start");
        Assert.True(await Manager.RestoreAsync());
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.Exists);
        Assert.Equal(SessionState.Stopped, Manager.GetState(A));
        Assert.Contains(NoticeCodes.TimeServiceRestarted, _rig.Notices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 비정상_종료_뒤의_다음_시작은_서비스를_다시_시작한다(bool timeServer)
    {
        _rig.TimeService.Running = false;
        _rig.Store.TimeServiceStopped = true;
        Assert.True(await Manager.StartAsync(Request(timeServer: timeServer)));
        Assert.Equal(1, Steps.Count("time-start"));
        Assert.Equal(NoticeCodes.TimeServiceRestarted, _rig.Notices[0]);
        Assert.Equal(!timeServer, _rig.TimeService.Running);
        await Manager.StopAsync();
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.Exists);
    }

    [Fact]
    public async Task 남은_서비스를_시작하지_못해도_DHCP는_시작한다()
    {
        _rig.TimeService.Running = false;
        _rig.Store.TimeServiceStopped = true;
        Steps.Fail["time-start"] = new IOException("boom");
        Assert.True(await Manager.StartAsync(Request(timeServer: false)));
        Assert.Equal(ErrorCodes.TimeServiceStartFailed, Assert.Single(_rig.Errors));
        Assert.True(_rig.Store.TimeServiceStopped);
    }

    [Fact]
    public async Task 복원_명령은_서비스_표시만_있어도_되돌린다()
    {
        _rig.TimeService.Running = false;
        _rig.Store.TimeServiceStopped = true;
        Assert.True(await Manager.RestoreAsync());
        Assert.True(_rig.TimeService.Running);
        Assert.False(_rig.Store.Exists);
        Assert.Equal([NoticeCodes.TimeServiceRestarted], _rig.Notices);
    }

    [Fact]
    public async Task 시간_요청에_답하고_화면_알림은_빈도를_제한한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        var ntp = _rig.Ntp[A];
        ntp.Deliver(new byte[10], Client);
        ntp.Deliver(NtpRequest(), new IPEndPoint(IPAddress.Parse("198.51.100.9"), 123));
        ntp.Deliver(NtpRequest(), Client);
        ntp.Deliver(NtpRequest(), Client);
        await _rig.Until(() => { lock (ntp.Sent) return ntp.Sent.Count == 2; });
        Assert.All(ntp.Sent, s => Assert.Equal((48, Client), (s.Data.Length, s.To)));
        Assert.Equal(42UL, BinaryPrimitives.ReadUInt64BigEndian(ntp.Sent[0].Data.AsSpan(24)));
        Assert.Equal((A, Client.Address), Assert.Single(_rig.TimeServed));
    }

    [Fact]
    public async Task 보내기_실패는_다음_요청을_막지_않는다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        var ntp = _rig.Ntp[A];
        ntp.FailSends = 1;
        ntp.Deliver(NtpRequest(), Client);
        ntp.Deliver(NtpRequest(), Client);
        await _rig.Until(() => _rig.TimeServed.Count == 1);
        Assert.Single(ntp.Sent);
    }

    [Fact]
    public async Task 링크가_다시_붙으면_소켓을_다시_연다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        var first = _rig.Ntp[A];
        var adapter = _rig.Adapters.GetAdapters()[0];
        _rig.Adapters.Replace(adapter with { IsUp = false });
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.LinkDown), TimeSpan.FromSeconds(1));
        _rig.Adapters.Replace(adapter with { IsUp = true });
        await _rig.Until(() => Steps.Count("ntp") == 2, TimeSpan.FromSeconds(1));
        Assert.True(first.Disposed);
        Assert.True(await Offers42());
        _rig.Ntp[A].Deliver(NtpRequest(), Client);
        await _rig.Until(() => _rig.TimeServed.Count == 1);
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 주소를_다시_넣은_뒤에도_동작한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        var adapter = _rig.Adapters.GetAdapters()[0];
        _rig.Adapters.Replace(adapter with { Address = null, PrefixLength = 0 });
        await _rig.Until(() => Steps.Count("ntp") == 2, TimeSpan.FromSeconds(1));
        Assert.True(await Offers42());
    }

    [Fact]
    public async Task 아직_쓸_수_없는_주소면_기다렸다가_연다()
    {
        Steps.Fail["ntp"] = new SocketException((int)SocketError.AddressNotAvailable);
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Empty(_rig.Errors);
        Assert.False(await Offers42());
        Assert.False(_rig.TimeService.Running);
        Steps.Fail.Remove("ntp");
        await _rig.Until(() => _rig.Ntp.ContainsKey(A), TimeSpan.FromSeconds(1));
        await _rig.Until(() => Steps.Count("ntp-ready") == 1, TimeSpan.FromSeconds(1));
        Assert.True(await Offers42());
    }

    [Fact]
    public async Task 동작_중에_123번을_잃으면_시간_서버만_끝난다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        // Windows가 서비스를 다시 시작해 123번을 가져갔다
        _rig.TimeService.Running = true;
        Steps.Fail["ntp"] = new SocketException((int)SocketError.AccessDenied);
        _rig.Ntp[A].Break();
        await _rig.Until(() => _rig.Errors.Contains(ErrorCodes.TimePortInUse), TimeSpan.FromSeconds(1));
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.TimeServiceRestarted), TimeSpan.FromSeconds(1));
        Assert.Equal(SessionState.Running, Manager.GetState(A));
        Assert.False(await Offers42());
        Assert.False(_rig.Store.TimeServiceStopped);
        Assert.Equal(1, Steps.Count("time-stop")); // 동작 중에 다시 멈추지 않는다
        var tries = Steps.Count("ntp");
        for (var i = 0; i < 5; i++) { _rig.Time.Advance(TimeSpan.FromSeconds(2)); await Task.Delay(20); }
        Assert.Equal(tries, Steps.Count("ntp"));
        Assert.Single(_rig.Errors);
    }

    [Fact]
    public async Task Linux_안내는_DHCP와_시간_서버를_함께_보인다()
    {
        _rig.Firewall.Guidance = "allow 67";
        _rig.Firewall.TimeGuidance = "allow 123";
        Assert.True(await Manager.StartAsync(Request()));
        var notice = Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.FirewallManual);
        Assert.Equal("allow 67\nallow 123", notice.Args[0]);
    }
}
