using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

public class TransportTests
{
    private static readonly MacAddress Device = new(0x020000000099);

    private static byte[] Request(MacAddress mac, uint xid = 1, byte op = 1)
        => new DhcpMessage { Op = op, Xid = xid, ClientMac = mac, Type = DhcpMessageType.Discover }.ToBytes();

    private static int LoopbackIndex => System.Net.NetworkInformation.NetworkInterface.LoopbackInterfaceIndex;

    private static DhcpTransport Create(int? index = null) => new(new DhcpTransportOptions(
        IPAddress.Loopback, 0, IPAddress.Loopback, index ?? LoopbackIndex, null, new HashSet<MacAddress> { Sample.Mac }, Pin: index is null));

    private static async Task<byte[]> FirstAsync(DhcpTransport transport, CancellationToken cancel)
    {
        await foreach (var data in transport.ReceiveAsync(cancel)) return data;
        throw new InvalidOperationException("ended");
    }

    private static async Task SendTo(int port, params byte[][] packets)
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        foreach (var p in packets) await client.SendAsync(p, new IPEndPoint(IPAddress.Loopback, port));
    }

    [Fact]
    public void 요청이_아니거나_PC_자신의_것은_버린다()
    {
        var own = new HashSet<MacAddress> { Sample.Mac };
        Assert.True(PacketFilter.Accept(Request(Device), own));
        Assert.False(PacketFilter.Accept(Request(Sample.Mac), own));
        Assert.False(PacketFilter.Accept(Request(Device, op: 2), own));
        Assert.False(PacketFilter.Accept(Request(new MacAddress(0)), own));
        Assert.False(PacketFilter.Accept(Request(new MacAddress(0xFFFFFFFFFFFF)), own));
        Assert.False(PacketFilter.Accept(Request(Device).AsSpan(0, 100), own));
        var token = Request(Device);
        token[1] = 6;
        Assert.False(PacketFilter.Accept(token, own));
    }

    [Fact]
    public async Task 받은_요청을_넘기고_자신의_요청은_버린다()
    {
        await using var transport = Create();
        using var timeout = new CancellationTokenSource(5000);
        await SendTo(transport.LocalPort, Request(Sample.Mac, 1), Request(Device, 2));
        var data = await FirstAsync(transport, timeout.Token);
        Assert.Equal(Request(Device, 2), data);
    }

    [Fact]
    public async Task 다른_어댑터로_들어오면_버린다()
    {
        await using var transport = Create(index: 9999);
        using var timeout = new CancellationTokenSource(500);
        await SendTo(transport.LocalPort, Request(Device));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FirstAsync(transport, timeout.Token));
    }

    [Fact]
    public async Task 서버_주소와_수신_포트에서_보낸다()
    {
        await using var transport = Create();
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(5000);
        await transport.SendAsync([1, 2, 3], (IPEndPoint)client.Client.LocalEndPoint!, timeout.Token);
        var received = await client.ReceiveAsync(timeout.Token);
        Assert.Equal(new byte[] { 1, 2, 3 }, received.Buffer);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, transport.LocalPort), received.RemoteEndPoint);
    }

    [Fact]
    public async Task 닫힌_포트로_보낸_뒤에도_계속_받는다()
    {
        await using var transport = Create();
        int closed;
        using (var temp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) closed = ((IPEndPoint)temp.Client.LocalEndPoint!).Port;
        using var timeout = new CancellationTokenSource(5000);
        var receive = FirstAsync(transport, timeout.Token);
        await transport.SendAsync([1], new IPEndPoint(IPAddress.Loopback, closed), timeout.Token);
        await Task.Delay(100);
        await SendTo(transport.LocalPort, Request(Device));
        Assert.NotEmpty(await receive);
    }

    [Fact]
    public async Task 소켓이_닫혀도_다시_열어_받는다()
    {
        await using var transport = Create();
        using var timeout = new CancellationTokenSource(5000);
        transport.BreakSocketsForTest();
        var receive = FirstAsync(transport, timeout.Token);
        while (!receive.IsCompleted)
        {
            await SendTo(transport.LocalPort, Request(Device));
            await Task.Delay(100, timeout.Token);
        }
        Assert.NotEmpty(await receive);
    }

    [Fact]
    public async Task 서버_주소를_아직_쓸_수_없어도_수신은_한다()
    {
        // 링크가 없으면 추가한 주소가 Tentative라 송신 소켓을 묶지 못한다
        await using var transport = new DhcpTransport(new DhcpTransportOptions(IPAddress.Loopback, 0,
            IPAddress.Parse("192.0.2.1"), LoopbackIndex, null, new HashSet<MacAddress>()));
        using var timeout = new CancellationTokenSource(5000);
        await SendTo(transport.LocalPort, Request(Device));
        Assert.NotEmpty(await FirstAsync(transport, timeout.Token));
        await Assert.ThrowsAsync<SocketException>(() =>
            transport.SendAsync([1], new IPEndPoint(IPAddress.Loopback, 9), timeout.Token));
    }

    [Fact]
    public async Task Linux에서_장치에_묶어도_주고받는다()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var transport = new DhcpTransport(new DhcpTransportOptions(
            IPAddress.Loopback, 0, IPAddress.Loopback, LoopbackIndex, "lo", new HashSet<MacAddress>()));
        using var timeout = new CancellationTokenSource(5000);
        await SendTo(transport.LocalPort, Request(Device));
        Assert.NotEmpty(await FirstAsync(transport, timeout.Token));
    }

    [Fact]
    public void 이미_쓰는_포트면_열지_못한다()
    {
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)other.LocalEndPoint!).Port;
        var e = Assert.Throws<SocketException>(() => new DhcpTransport(new DhcpTransportOptions(
            IPAddress.Loopback, port, IPAddress.Loopback, LoopbackIndex, null, new HashSet<MacAddress>())));
        Assert.Contains(e.SocketErrorCode, new[] { SocketError.AddressAlreadyInUse, SocketError.AccessDenied });
    }

    private static int FreePort()
    {
        using var temp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)temp.Client.LocalEndPoint!).Port;
    }

    private static DhcpTransport Shared(DhcpListeners listeners, string server, int index, int port) => new(
        new DhcpTransportOptions(IPAddress.Loopback, port, IPAddress.Parse(server), index, null,
            new HashSet<MacAddress> { Sample.Mac }, Pin: false), listeners);

    [Fact]
    public async Task 둘째_세션은_우리_소켓_때문에_실패하지_않고_자기_어댑터의_요청만_받는다()
    {
        var listeners = new DhcpListeners();
        var port = FreePort();
        await using var first = Shared(listeners, "127.0.0.1", LoopbackIndex, port);
        await using var second = Shared(listeners, "127.0.0.2", 9999, port);
        Assert.Equal(port, second.LocalPort);
        using var timeout = new CancellationTokenSource(5000);
        using var quiet = new CancellationTokenSource(500);
        var other = FirstAsync(second, quiet.Token);
        await SendTo(port, Request(Device, 7));
        Assert.Equal(Request(Device, 7), await FirstAsync(first, timeout.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
    }

    [Fact]
    public async Task 수신_소켓은_하나를_나누어_쓰고_마지막이_닫힐_때_닫는다()
    {
        var listeners = new DhcpListeners();
        var port = FreePort();
        var first = Shared(listeners, "127.0.0.1", 9999, port);
        await using var second = Shared(listeners, "127.0.0.2", LoopbackIndex, port);
        Assert.Equal(1, listeners.Count);
        await first.DisposeAsync();
        using var timeout = new CancellationTokenSource(5000);
        var receive = FirstAsync(second, timeout.Token);
        await SendTo(port, Request(Device));
        Assert.NotEmpty(await receive);
        await second.DisposeAsync();
        Assert.Equal(0, listeners.Count);
        // 모두 닫으면 다시 남의 프로그램을 검사한다
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, port));
        Assert.Throws<SocketException>(() => Shared(listeners, "127.0.0.1", LoopbackIndex, port));
        Assert.Equal(0, listeners.Count);
    }

    [Fact]
    public async Task PC_자신의_요청은_넘기지_않지만_xid는_알린다()
    {
        await using var transport = Create();
        var seen = new System.Collections.Concurrent.ConcurrentQueue<uint>();
        transport.RequestSeen += seen.Enqueue;
        using var timeout = new CancellationTokenSource(5000);
        var receive = FirstAsync(transport, timeout.Token);
        await SendTo(transport.LocalPort, Request(Sample.Mac, 41), Request(Device, 42, op: 2), Request(Device, 43));
        Assert.Equal(Request(Device, 43), await receive);
        Assert.Equal([41u, 43u], seen);
    }

    [Fact]
    public void 두_소켓에_겹쳐_온_같은_자료는_한_번만_넘긴다()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var filter = new DuplicateFilter(time);
        Assert.True(filter.Add(0, [1, 2]));
        Assert.False(filter.Add(1, [1, 2]));
        // 같은 소켓으로 다시 온 것은 장비의 재전송이다
        Assert.True(filter.Add(0, [1, 2]));
        Assert.True(filter.Add(1, [3]));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(filter.Add(1, [1, 2]));
    }
}

public class UdpProbeSocketTests
{
    [Fact]
    public async Task 루프백에서_보내고_받은_인터페이스를_알려준다()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var index = System.Net.NetworkInformation.NetworkInterface.LoopbackInterfaceIndex;
        using var socket = new UdpProbeSocket(IPAddress.Loopback, 0, (IPEndPoint)server.Client.LocalEndPoint!, index, null);
        using var timeout = new CancellationTokenSource(5000);
        await socket.SendAsync([7], timeout.Token);
        var request = await server.ReceiveAsync(timeout.Token);
        await server.SendAsync(new byte[] { 8, 9 }, request.RemoteEndPoint, timeout.Token);
        var reply = await socket.ReceiveAsync(timeout.Token);
        Assert.Equal((2, IPAddress.Loopback, index), (reply.Data.Length, reply.From, reply.InterfaceIndex));
    }
}
