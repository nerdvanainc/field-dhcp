using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>TFTP 서버의 권한 쪽(설계 13장). 방화벽과 69번은 가짜다.</summary>
public sealed class TftpSessionTests : IAsyncLifetime
{
    private const string A = Sample.WinId, B = "{22222222-2222-3333-4444-555555555555}", Boot = "pxelinux.0";
    private static readonly IPEndPoint Client = new(IPAddress.Parse("192.168.100.100"), 40000);

    private readonly Rig _rig = new();

    public TftpSessionTests() => _rig.Adapters.Set(Sample.Adapter(A) with { Name = "LAN A" },
        Sample.Adapter(B, index: 8) with { Name = "LAN B", Mac = new MacAddress(0x020000000002) });

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private ServerManager Manager => _rig.Session;
    private Steps Steps => _rig.Steps;

    private static SessionRequest Request(string id = A, string server = "192.168.100.1", bool tftp = true,
        string? boot = Boot, bool timeServer = false)
    {
        var request = Rig.Request(server: server) with { AdapterId = id };
        return request with { Config = request.Config with { Tftp = tftp, BootFile = boot, TimeServer = timeServer } };
    }

    private static byte[] Read(string name = "a") => new TftpRequest(false, name, TftpMode.Octet, new()).ToBytes();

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

    private async Task<string?> OfferedBootFile(string adapterId = A)
    {
        var offer = await Offer(adapterId);
        Assert.Equal(offer.Options.ContainsKey(67), offer.Options.ContainsKey(66));
        return offer.Options.TryGetValue(67, out var name) ? Encoding.ASCII.GetString(name) : null;
    }

    private int At(string step) => Steps.Log.ToList().IndexOf(step);

    [Fact]
    public async Task 끄면_69번을_건드리지_않고_부팅_파일_이름이_있어도_알리지_않는다()
    {
        Assert.True(await Manager.StartAsync(Request(tftp: false)));
        Assert.Equal((0, 0), (Steps.CountFor("open-tftp", A), Steps.Count("tftp")));
        Assert.Null(await OfferedBootFile());
        await Manager.StopAsync();
        Assert.Equal(0, Steps.CountFor("close-tftp", A));
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 켜면_그_대역만_열고_부팅_정보를_알리며_끝나면_닫는다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(At("open-tftp") < At("tftp"));
        Assert.Equal((IPAddress.Parse("192.168.100.1"), 24), _rig.Firewall.TftpScope[A]);
        Assert.Equal(Boot, await OfferedBootFile());

        await Manager.StopAsync();
        Assert.True(_rig.Tftp[A].Disposed);
        Assert.Equal(1, Steps.CountFor("close-tftp", A));
        Assert.True(At("tftp-dispose") < At("close-tftp"));
        Assert.Equal(SessionState.Stopped, Manager.GetState(A));
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 같은_대역의_RRQ와_WRQ만_어댑터와_함께_넘긴다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        var tftp = _rig.Tftp[A];
        tftp.Deliver(new TftpAck(1).ToBytes(), Client);
        tftp.Deliver(Read(), new IPEndPoint(IPAddress.Parse("198.51.100.9"), 40000));
        tftp.Deliver(new byte[TftpRequestGate.MaxLength + 1], Client);
        var write = new TftpRequest(true, "b", TftpMode.Octet, new()).ToBytes();
        tftp.Deliver(Read(), Client);
        tftp.Deliver(write, Client);
        await _rig.Until(() => _rig.TftpRequests.Count == 2);
        var requests = _rig.TftpRequests;
        Assert.All(requests, r => Assert.Equal((A, Client), (r.Id, r.Request.From)));
        Assert.Equal(Read(), requests[0].Request.Data);
        Assert.Equal(write, requests[1].Request.Data);
    }

    [Fact]
    public async Task 한_장비가_쏟아_내는_요청은_제한한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        for (var i = 0; i < 500; i++) _rig.Tftp[A].Deliver(Read(), Client);
        _rig.Tftp[A].Deliver(Read(), new IPEndPoint(IPAddress.Parse("192.168.100.101"), 40000));
        await _rig.Until(() => _rig.TftpRequests.Count == TftpRequestGate.Burst + 1);
        await Task.Delay(50);
        Assert.Equal(TftpRequestGate.Burst + 1, _rig.TftpRequests.Count);
    }

    [Theory]
    [InlineData(SocketError.AddressAlreadyInUse)]
    [InlineData(SocketError.AccessDenied)]
    public async Task 포트를_쓰는_프로그램이_있으면_TFTP만_끄고_부팅_정보도_넣지_않는다(SocketError error)
    {
        Steps.Fail["tftp"] = new SocketException((int)error);
        Assert.True(await Manager.StartAsync(Request(timeServer: true)));
        var failure = Assert.Single(_rig.ErrorList);
        Assert.Equal(ErrorCodes.TftpPortInUse, failure.Code);
        Assert.Equal("other.exe (PID 42)", failure.Args[0]);
        Assert.Equal(SessionState.Running, Manager.GetState(A));
        Assert.Equal(1, Steps.CountFor("close-tftp", A));
        var offer = await Offer();
        Assert.False(offer.Options.ContainsKey(67));
        Assert.True(offer.Options.ContainsKey(42));
    }

    [Fact]
    public async Task 방화벽이_실패하면_69번을_열지_않는다()
    {
        Steps.Fail["open-tftp"] = new IOException("denied");
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Equal(ErrorCodes.TftpFirewallFailed, Assert.Single(_rig.Errors));
        Assert.Equal(0, Steps.Count("tftp"));
        Assert.Null(await OfferedBootFile());
    }

    [Fact]
    public async Task 동작_중에_수신이_고장_나면_TFTP만_끄고_알린다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        _rig.Tftp[A].Break();
        await _rig.Until(() => _rig.Errors.Contains(ErrorCodes.TftpServerFailed), TimeSpan.FromSeconds(1));
        await _rig.Until(() => Steps.CountFor("close-tftp", A) == 1, TimeSpan.FromSeconds(1));
        Assert.Equal(SessionState.Running, Manager.GetState(A));
        Assert.Null(await OfferedBootFile());
        for (var i = 0; i < 5; i++) { _rig.Time.Advance(TimeSpan.FromSeconds(2)); await Task.Delay(20); }
        Assert.Equal(1, Steps.Count("tftp"));
        Assert.Single(_rig.Errors);
    }

    [Fact]
    public async Task 링크가_다시_붙으면_69번을_다시_연다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        var first = _rig.Tftp[A];
        var adapter = _rig.Adapters.GetAdapters()[0];
        _rig.Adapters.Replace(adapter with { IsUp = false });
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.LinkDown), TimeSpan.FromSeconds(1));
        _rig.Adapters.Replace(adapter with { IsUp = true });
        await _rig.Until(() => Steps.Count("tftp") == 2, TimeSpan.FromSeconds(1));
        Assert.True(first.Disposed);
        _rig.Tftp[A].Deliver(Read(), Client);
        await _rig.Until(() => _rig.TftpRequests.Count == 1);
        Assert.Equal(Boot, await OfferedBootFile());
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 아직_쓸_수_없는_주소면_기다렸다가_연다()
    {
        Steps.Fail["tftp"] = new SocketException((int)SocketError.AddressNotAvailable);
        Assert.True(await Manager.StartAsync(Request()));
        Assert.Empty(_rig.Errors);
        Assert.Null(await OfferedBootFile());
        Steps.Fail.Remove("tftp");
        await _rig.Until(() => _rig.Tftp.ContainsKey(A), TimeSpan.FromSeconds(1));
        await _rig.Until(() => Steps.Count("tftp") >= 2, TimeSpan.FromSeconds(1));
        Assert.Equal(Boot, await OfferedBootFile());
    }

    [Fact]
    public async Task 어댑터마다_따로_열고_하나를_꺼도_남은_것은_동작한다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Assert.True(await Manager.StartAsync(Request(B, "192.168.101.1")));
        await Manager.StopAsync(A);
        Assert.True(_rig.Tftp[A].Disposed);
        Assert.False(_rig.Tftp[B].Disposed);
        Assert.Equal(0, Steps.CountFor("close-tftp", B));
        _rig.Tftp[B].Deliver(Read(), new IPEndPoint(IPAddress.Parse("192.168.101.100"), 40000));
        await _rig.Until(() => _rig.TftpRequests.Count == 1);
        Assert.Equal(B, _rig.TftpRequests[0].Id);
    }

    [Fact]
    public async Task 규칙을_지우지_못하면_복원_필요_상태다()
    {
        Assert.True(await Manager.StartAsync(Request()));
        Steps.Fail["close-tftp"] = new IOException("busy");
        await Manager.StopAsync();
        Assert.Equal(ErrorCodes.FirewallCloseFailed, Assert.Single(_rig.Errors));
        Assert.Equal(SessionState.Faulted, Manager.GetState(A));
    }

    [Fact]
    public async Task Linux_안내는_DHCP와_TFTP를_함께_보인다()
    {
        _rig.Firewall.Guidance = "allow 67";
        _rig.Firewall.TftpGuidance = "allow 69";
        Assert.True(await Manager.StartAsync(Request()));
        var notice = Assert.Single(_rig.NoticeList, n => n.Code == NoticeCodes.FirewallManual);
        Assert.Equal("allow 67\nallow 69", notice.Args[0]);
    }
}

/// <summary>루프백의 빈 포트만 연다. 69번은 건드리지 않는다.</summary>
public class TftpListenerTests
{
    [Fact]
    public async Task 요청과_보낸_곳을_돌려준다()
    {
        await using var listener = new TftpListener(new NtpTransportOptions(
            IPAddress.Loopback, 0, NetworkInterface.LoopbackInterfaceIndex, null, Pin: false));
        using var timeout = new CancellationTokenSource(5000);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(new byte[] { 0, 1, 2 }, new IPEndPoint(IPAddress.Loopback, listener.LocalPort));
        await foreach (var data in listener.ReceiveAsync(timeout.Token))
        {
            Assert.Equal([0, 1, 2], data.Data);
            Assert.Equal((IPEndPoint)client.Client.LocalEndPoint!, data.From);
            return;
        }
        Assert.Fail("ended");
    }
}
