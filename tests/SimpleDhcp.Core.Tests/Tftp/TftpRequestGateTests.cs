using System.Net;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Core.Tests.Tftp;

/// <summary>권한 프로세스가 화면에 넘길 요청을 고르는 곳.</summary>
public class TftpRequestGateTests
{
    private static readonly IPAddress Server = IPAddress.Parse("192.168.100.1");
    private readonly FakeTimeProvider _time = new();
    private readonly TftpRequestGate _gate;

    public TftpRequestGateTests() => _gate = new TftpRequestGate(Server, 24, _time);

    private static IPEndPoint From(string ip = "192.168.100.100", int port = 40000) => new(IPAddress.Parse(ip), port);

    private static byte[] Read(string name = "a.bin") => new TftpRequest(false, name, TftpMode.Octet, new()).ToBytes();

    [Fact]
    public void 읽기와_쓰기_요청만_넘긴다()
    {
        Assert.True(_gate.Accept(Read(), From()));
        Assert.True(_gate.Accept(new TftpRequest(true, "b", TftpMode.NetAscii, new(1428)).ToBytes(), From()));
        foreach (var packet in new TftpPacket[] { new TftpAck(1), new TftpData(1, new byte[3]), new TftpError(0, "x") })
            Assert.False(_gate.Accept(packet.ToBytes(), From()));
        Assert.False(_gate.Accept([0, 1, 65], From()));
        Assert.False(_gate.Accept([], From()));
    }

    [Fact]
    public void 크기_상한을_넘으면_버린다()
    {
        var fit = Read(new string('a', TftpRequestGate.MaxLength - 2 - 1 - "octet".Length - 1));
        Assert.Equal(TftpRequestGate.MaxLength, fit.Length);
        Assert.True(_gate.Accept(fit, From()));
        Assert.False(_gate.Accept([.. fit, 0], From()));
    }

    [Theory]
    [InlineData("192.168.101.5", 40000)]
    [InlineData("192.168.100.1", 40000)]
    [InlineData("192.168.100.0", 40000)]
    [InlineData("192.168.100.255", 40000)]
    [InlineData("192.168.100.100", 0)]
    public void 같은_대역의_다른_장비가_보낸_것만_넘긴다(string ip, int port)
        => Assert.False(_gate.Accept(Read(), From(ip, port)));

    [Fact]
    public void 장비별_횟수를_제한하고_시간이_지나면_다시_받는다()
    {
        for (var i = 0; i < TftpRequestGate.Burst; i++) Assert.True(_gate.Accept(Read(), From()));
        Assert.False(_gate.Accept(Read(), From()));
        // 포트를 바꿔도 같은 장비다
        Assert.False(_gate.Accept(Read(), From(port: 40001)));
        Assert.True(_gate.Accept(Read(), From("192.168.100.101")));
        _time.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < TftpRequestGate.PerSecond; i++) Assert.True(_gate.Accept(Read(), From()));
        Assert.False(_gate.Accept(Read(), From()));
    }

    [Fact]
    public void 주소를_바꿔_가며_보내도_전체_횟수를_넘지_못한다()
    {
        var accepted = 0;
        for (var i = 0; i < 2000; i++)
            if (_gate.Accept(Read(), From($"192.168.100.{2 + i % 250}"))) accepted++;
        Assert.Equal(TftpRequestGate.TotalBurst, accepted);
        Assert.True(_gate.Tracked <= TftpRequestGate.MaxClients);
    }

    [Fact]
    public void 버린_것은_횟수를_쓰지_않는다()
    {
        for (var i = 0; i < 1000; i++) _gate.Accept(new TftpAck(1).ToBytes(), From());
        Assert.True(_gate.Accept(Read(), From()));
        Assert.Equal(1, _gate.Tracked);
    }
}
