using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SimpleDhcp.Platform.Tests;

/// <summary>루프백의 빈 포트만 연다. 123번은 건드리지 않는다.</summary>
public class NtpTransportTests
{
    private static NtpTransport Create(int? index = null, int port = 0) => new(new NtpTransportOptions(
        IPAddress.Loopback, port, index ?? NetworkInterface.LoopbackInterfaceIndex, null, Pin: false));

    private static async Task<NtpDatagram> FirstAsync(NtpTransport transport, CancellationToken cancel)
    {
        await foreach (var data in transport.ReceiveAsync(cancel)) return data;
        throw new InvalidOperationException("ended");
    }

    [Fact]
    public async Task 요청을_받고_보낸_곳에_답한다()
    {
        await using var transport = Create();
        using var timeout = new CancellationTokenSource(5000);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(new byte[] { 1, 2, 3 }, new IPEndPoint(IPAddress.Loopback, transport.LocalPort));
        var got = await FirstAsync(transport, timeout.Token);
        Assert.Equal([1, 2, 3], got.Data);
        Assert.Equal((IPEndPoint)client.Client.LocalEndPoint!, got.From);

        await transport.SendAsync([4, 5], got.From, timeout.Token);
        var reply = await client.ReceiveAsync(timeout.Token);
        Assert.Equal([4, 5], reply.Buffer);
        Assert.Equal(transport.LocalPort, reply.RemoteEndPoint.Port);
    }

    [Fact]
    public async Task 다른_어댑터로_들어오면_버린다()
    {
        await using var transport = Create(index: 9999);
        using var timeout = new CancellationTokenSource(500);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(new byte[48], new IPEndPoint(IPAddress.Loopback, transport.LocalPort));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FirstAsync(transport, timeout.Token));
    }

    [Fact]
    public async Task 다른_소켓이_쓰는_포트는_SocketException이다()
    {
        await using var first = Create();
        Assert.Throws<SocketException>(() => Create(port: first.LocalPort));
    }
}
