using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;

namespace SimpleDhcp.Core.Tests.Diagnostics;

public sealed class ConnectionAdvisorTests
{
    private static readonly MacAddress A = new(0x020000000001), B = new(0x020000000002);
    private readonly FakeTimeProvider _time = new();
    private readonly ConnectionAdvisor _advisor;

    public ConnectionAdvisorTests()
    {
        _advisor = new ConnectionAdvisor(_time);
        _advisor.Start();
    }

    private void Wait(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));
    private AdviceKind? Kind => _advisor.Current?.Kind;
    private void Discover(MacAddress mac) => _advisor.Observe(new(DhcpActivityKind.Discover, mac));
    private void Offer(MacAddress mac) => _advisor.Observe(new(DhcpActivityKind.Offer, mac));
    private void Request(MacAddress mac) => _advisor.Observe(new(DhcpActivityKind.Request, mac));

    [Fact]
    public void 시작하지_않았거나_멈춘_뒤에는_안내가_없다()
    {
        var idle = new ConnectionAdvisor(_time);
        idle.SetLink(false);
        Assert.Null(idle.Current);
        _advisor.SetLink(false);
        _advisor.Stop();
        Assert.Null(Kind);
    }

    [Fact]
    public void 링크가_없으면_바로_알린다()
    {
        _advisor.SetLink(false);
        Assert.Equal(AdviceKind.NoLink, Kind);
        _advisor.SetLink(true);
        Assert.Null(Kind);
    }

    [Fact]
    public void 요청이_30초_동안_없으면_고정_IP를_의심한다()
    {
        Wait(29.9);
        Assert.Null(Kind);
        Wait(0.1);
        Assert.Equal(AdviceKind.NoRequest, Kind);
        Discover(A);
        Assert.Null(Kind);
    }

    [Fact]
    public void 요청_없는_시간은_링크가_다시_붙은_때부터_센다()
    {
        Discover(A);
        _advisor.SetLink(false);
        Wait(100);
        _advisor.SetLink(true);
        Wait(29);
        Assert.Null(Kind);
        Wait(1);
        Assert.Equal(AdviceKind.NoRequest, Kind);
    }

    [Fact]
    public void OFFER_뒤_10초_안에_REQUEST가_없으면_알린다()
    {
        Discover(A);
        Offer(A);
        Wait(9.9);
        Assert.Null(Kind);
        Wait(0.1);
        Assert.Equal(AdviceKind.OfferNotAccepted, Kind);
        Request(A);
        Assert.Null(Kind);
    }

    [Fact]
    public void 되풀이한_OFFER는_10초를_다시_세지_않는다()
    {
        Offer(A);
        Wait(6);
        Discover(A);
        Offer(A);
        Wait(4);
        Assert.Equal(AdviceKind.OfferNotAccepted, Kind);
    }

    [Fact]
    public void 다른_장비의_REQUEST는_기다리던_OFFER를_지우지_않는다()
    {
        Offer(A);
        Request(B);
        Wait(10);
        Assert.Equal(AdviceKind.OfferNotAccepted, Kind);
    }

    [Fact]
    public void 사라진_장비의_OFFER는_한참_뒤에_버린다()
    {
        Offer(A);
        Wait(91);
        Assert.Null(Kind);
    }

    [Fact]
    public void 줄_IP가_없으면_알리고_다시_제안하면_지운다()
    {
        Discover(A);
        _advisor.PoolExhausted();
        Assert.Equal(AdviceKind.PoolExhausted, Kind);
        Offer(B);
        Assert.Null(Kind);
    }

    [Fact]
    public void 장비가_IP를_받으면_모든_안내가_사라지고_끊기면_다시_나온다()
    {
        Offer(B);
        _advisor.PoolExhausted();
        _advisor.SetSpeed(100_000_000);
        _advisor.Granted(A);
        Wait(60);
        Assert.Null(Kind);
        _advisor.SetLink(false);
        Assert.Equal(AdviceKind.NoLink, Kind);
    }

    [Fact]
    public void 받은_IP를_반납하면_다시_진단한다()
    {
        Discover(A);
        _advisor.Granted(A);
        _advisor.Released(A);
        _advisor.SetSpeed(10_000_000);
        Assert.Equal(AdviceKind.SlowLink, Kind);
    }

    [Fact]
    public void 이분_안에_세_번_끊기면_접촉_불량을_의심한다()
    {
        for (var i = 0; i < 2; i++)
        {
            _advisor.SetLink(false);
            _advisor.SetLink(false); // 같은 상태의 반복은 세지 않는다
            Wait(10);
            _advisor.SetLink(true);
        }
        Assert.Null(Kind);
        _advisor.SetLink(false);
        Assert.Equal(AdviceKind.LinkFlapping, Kind);
        _advisor.SetLink(true);
        Assert.Equal(AdviceKind.LinkFlapping, Kind);
        Discover(A);
        Wait(101); // 첫 끊김에서 2분이 지났다
        Assert.Null(Kind);
    }

    [Theory]
    [InlineData(10_000_000L, 10)]
    [InlineData(100_000_000L, 100)]
    [InlineData(1_000_000_000L, 0)]
    [InlineData(2_500_000_000L, 0)]
    public void 느린_연결_속도는_정보로만_알린다(long bps, int mbps)
    {
        _advisor.SetSpeed(bps);
        Discover(A);
        Assert.Equal(mbps == 0 ? null : new Advice(AdviceKind.SlowLink, mbps), _advisor.Current);
    }

    [Fact]
    public void 다른_안내가_있으면_속도보다_먼저다()
    {
        _advisor.SetSpeed(100_000_000);
        Wait(30);
        Assert.Equal(AdviceKind.NoRequest, Kind);
    }

    [Fact]
    public void 다시_시작하면_이전_실행의_사건을_버린다()
    {
        Offer(A);
        _advisor.Granted(B);
        _advisor.SetLink(false);
        _advisor.Stop();
        _advisor.Start();
        Assert.Null(Kind);
        Wait(30);
        Assert.Equal(AdviceKind.NoRequest, Kind);
    }
}
