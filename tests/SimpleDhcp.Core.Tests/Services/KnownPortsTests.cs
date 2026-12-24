using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Tests.Services;

public class KnownPortsTests
{
    [Fact]
    public void 기본_목록은_설계의_23개다()
        => Assert.Equal(
            [21, 22, 23, 80, 81, 102, 443, 502, 554, 1883, 2222, 2323, 4840, 5000, 5900, 8000, 8080, 8081, 8443, 8883, 8888, 9100, 44818],
            KnownPorts.Default);

    [Theory]
    [InlineData(21, ServiceKind.Ftp)]
    [InlineData(22, ServiceKind.Ssh)]
    [InlineData(2222, ServiceKind.Ssh)]
    [InlineData(23, ServiceKind.Telnet)]
    [InlineData(2323, ServiceKind.Telnet)]
    [InlineData(80, ServiceKind.Http)]
    [InlineData(81, ServiceKind.Http)]
    [InlineData(5000, ServiceKind.Http)]
    [InlineData(8000, ServiceKind.Http)]
    [InlineData(8080, ServiceKind.Http)]
    [InlineData(8081, ServiceKind.Http)]
    [InlineData(8888, ServiceKind.Http)]
    [InlineData(443, ServiceKind.Https)]
    [InlineData(8443, ServiceKind.Https)]
    [InlineData(502, ServiceKind.Modbus)]
    [InlineData(102, ServiceKind.S7)]
    [InlineData(554, ServiceKind.Rtsp)]
    [InlineData(1883, ServiceKind.Mqtt)]
    [InlineData(8883, ServiceKind.Mqtt)]
    [InlineData(4840, ServiceKind.OpcUa)]
    [InlineData(5900, ServiceKind.Vnc)]
    [InlineData(9100, ServiceKind.Printer)]
    [InlineData(44818, ServiceKind.EtherNetIp)]
    [InlineData(12345, ServiceKind.Unknown)]
    public void 포트로_추정한다(int port, ServiceKind kind) => Assert.Equal(kind, KnownPorts.Guess(port));

    [Fact]
    public void 자료를_보내지_않는_포트_목록()
        => Assert.Equal([102, 502, 515, 2404, 4840, 5007, 9100, 9101, 9102, 9103, 9600, 20000, 44818], Enumerable.Range(1, 65535).Where(KnownPorts.IsPassiveOnly));

    [Theory]
    [InlineData("22", new[] { 22 })]
    [InlineData("22,80,8000-8003", new[] { 22, 80, 8000, 8001, 8002, 8003 })]
    [InlineData(" 80 , 22 ,80, 79-81 ", new[] { 22, 79, 80, 81 })]
    [InlineData("22,80,", new[] { 22, 80 })]
    [InlineData("1,65535", new[] { 1, 65535 })]
    [InlineData("5-5", new[] { 5 })]
    public void 목록을_읽는다(string text, int[] expected)
    {
        Assert.True(KnownPorts.TryParseList(text, out var ports));
        Assert.Equal(expected, ports);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("-5")]
    [InlineData("5-")]
    [InlineData("10-5")]
    [InlineData("1-2-3")]
    [InlineData("abc")]
    [InlineData("22 80")]
    [InlineData("+22")]
    [InlineData("99999999999999")]
    public void 잘못된_목록은_거부한다(string? text)
    {
        Assert.False(KnownPorts.TryParseList(text!, out var ports));
        Assert.Empty(ports);
    }

    [Fact]
    public void 전체_범위를_읽는다()
    {
        Assert.True(KnownPorts.TryParseList("1-65535", out var ports));
        Assert.Equal(65535, ports.Count);
    }
}
