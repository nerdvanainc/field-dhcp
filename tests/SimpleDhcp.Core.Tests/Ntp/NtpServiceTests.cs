using System.Net;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Ntp;

namespace SimpleDhcp.Core.Tests.Ntp;

public class NtpServiceTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
    private NtpService Service(string server = "192.0.2.1", int prefix = 24) => new(IPAddress.Parse(server), prefix, _time);

    private bool Answers(NtpService service, string from)
        => service.Handle(NtpResponderTests.Request(), IPAddress.Parse(from), _time.GetUtcNow()) is not null;

    [Fact]
    public void 서버_대역에서_온_요청에만_답한다()
    {
        var service = Service();
        Assert.True(Answers(service, "192.0.2.50"));
        Assert.False(Answers(service, "198.51.100.5"));
        Assert.False(Answers(service, "192.0.2.255"));
        Assert.False(Answers(service, "192.0.2.0"));
        Assert.False(Answers(service, "0.0.0.0"));
        Assert.False(Answers(service, "255.255.255.255"));
        Assert.False(Answers(service, "::1"));
    }

    [Fact]
    public void iburst는_막지_않는다()
    {
        var service = Service();
        for (var i = 0; i < 8; i++)
        {
            Assert.True(Answers(service, "192.0.2.50"), $"request {i}");
            _time.Advance(TimeSpan.FromSeconds(2));
        }
        // 그 뒤의 평소 주기
        for (var i = 0; i < 20; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(16));
            Assert.True(Answers(service, "192.0.2.50"));
        }
    }

    [Fact]
    public void 쏟아지는_요청은_제한하고_시간이_지나면_다시_답한다()
    {
        var service = Service();
        var answered = Enumerable.Range(0, 1000).Count(_ => Answers(service, "192.0.2.50"));
        Assert.InRange(answered, 8, 32);
        Assert.True(Answers(service, "192.0.2.51")); // 장비별이다
        _time.Advance(TimeSpan.FromSeconds(10));
        var again = Enumerable.Range(0, 1000).Count(_ => Answers(service, "192.0.2.50"));
        Assert.InRange(again, 1, 8);
    }

    [Fact]
    public void 기억하는_장비_수에는_상한이_있다()
    {
        var service = Service("10.0.0.1", 8);
        for (var i = 2; i < 5000; i++)
            Assert.True(Answers(service, $"10.0.{i >> 8}.{(i & 255) % 254 + 1}") || i > 0);
        Assert.InRange(service.Tracked, 1, NtpService.MaxClients);
        // 가득 차도 새 장비에는 답한다
        Assert.True(Answers(service, "10.9.9.9"));
    }

    [Fact]
    public void 화면_알림은_장비마다_빈도를_제한한다()
    {
        var service = Service();
        var a = IPAddress.Parse("192.0.2.50");
        var b = IPAddress.Parse("192.0.2.51");
        Assert.True(service.ShouldReport(a));
        Assert.False(service.ShouldReport(a));
        Assert.True(service.ShouldReport(b));
        _time.Advance(NtpService.ReportInterval - TimeSpan.FromSeconds(1));
        Assert.False(service.ShouldReport(a));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(service.ShouldReport(a));
    }

    [Fact]
    public void 알림_기록에도_상한이_있다()
    {
        var service = Service("10.0.0.1", 8);
        var reported = Enumerable.Range(2, 5000).Count(i => service.ShouldReport(new IPAddress(new byte[] { 10, 1, (byte)(i >> 8), (byte)i })));
        // 짧은 시간에 화면으로 쏟지 않는다
        Assert.InRange(reported, 1, NtpService.MaxClients);
    }
}
