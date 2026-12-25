using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;

namespace SimpleDhcp.Core.Tests.Diagnostics;

public sealed class ActivityThrottleTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly ActivityThrottle _throttle;

    public ActivityThrottleTests() => _throttle = new(_time);

    private static MacAddress Mac(int n) => new(0x020000000000UL + (ulong)n);
    private bool Allow(DhcpActivityKind kind, int n) => _throttle.Allow(new(kind, Mac(n)));
    private void Wait(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void 같은_장비의_같은_알림은_5초에_한_번이다()
    {
        Assert.True(Allow(DhcpActivityKind.Discover, 1));
        Assert.False(Allow(DhcpActivityKind.Discover, 1));
        Assert.True(Allow(DhcpActivityKind.Offer, 1));
        Assert.True(Allow(DhcpActivityKind.Discover, 2));
        Wait(5);
        Assert.True(Allow(DhcpActivityKind.Discover, 1));
    }

    [Fact]
    public void 알린_OFFER에_대한_REQUEST는_반드시_알린다()
    {
        Assert.True(Allow(DhcpActivityKind.Request, 1));
        Assert.False(Allow(DhcpActivityKind.Request, 1));
        Assert.True(Allow(DhcpActivityKind.Offer, 1));
        Assert.True(Allow(DhcpActivityKind.Request, 1));
        Assert.False(Allow(DhcpActivityKind.Request, 1));
    }

    [Fact]
    public void MAC을_바꿔_쏟아도_양이_제한되고_알린_OFFER의_답은_통과한다()
    {
        Assert.True(Allow(DhcpActivityKind.Offer, 1));
        var passed = 0;
        for (var n = 100; n < 10_100; n++)
        {
            if (Allow(DhcpActivityKind.Discover, n)) passed++;
            if (Allow(DhcpActivityKind.Offer, n)) passed++;
        }
        Assert.InRange(passed, 1, 200);
        Assert.True(Allow(DhcpActivityKind.Request, 1));
    }

    [Fact]
    public void 알리지_않은_OFFER는_없고_폭주가_끝나면_다시_알린다()
    {
        // 답하지 않는 장비가 쌓여도 영원히 막히지 않는다
        for (var i = 0; i < 40; i++)
        {
            for (var n = 0; n < 32; n++) Allow(DhcpActivityKind.Offer, 1000 + i * 32 + n);
            Wait(5);
        }
        Wait(90);
        Assert.True(Allow(DhcpActivityKind.Offer, 1));
    }

    [Fact]
    public void 주소_부족은_5초에_한_번이고_OFFER가_나가면_다시_알린다()
    {
        Assert.True(_throttle.AllowPoolExhausted());
        Assert.False(_throttle.AllowPoolExhausted());
        Allow(DhcpActivityKind.Offer, 1);
        Assert.True(_throttle.AllowPoolExhausted());
        Wait(5);
        Assert.True(_throttle.AllowPoolExhausted());
    }

    [Fact]
    public void Reset하면_곧바로_다시_알린다()
    {
        Allow(DhcpActivityKind.Discover, 1);
        _throttle.AllowPoolExhausted();
        _throttle.Reset();
        Assert.True(Allow(DhcpActivityKind.Discover, 1));
        Assert.True(_throttle.AllowPoolExhausted());
    }
}
