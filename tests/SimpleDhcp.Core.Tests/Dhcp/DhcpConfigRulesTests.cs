using System.Net;
using SimpleDhcp.Core.Dhcp;
using static SimpleDhcp.Core.Tests.Dhcp.DhcpTestData;

namespace SimpleDhcp.Core.Tests.Dhcp;

public class DhcpConfigRulesTests
{
    [Fact]
    public void 정상_설정() => Assert.Null(DhcpConfigRules.Validate(Config()));

    [Theory]
    [InlineData("192.0.3.100", "192.0.3.110", "pool-subnet")]
    [InlineData("192.0.2.100", "192.0.3.10", "pool-subnet")]
    [InlineData("192.0.2.110", "192.0.2.100", "pool-order")]
    [InlineData("192.0.2.0", "192.0.2.10", "pool-reserved")]
    [InlineData("192.0.2.200", "192.0.2.255", "pool-reserved")]
    public void 잘못된_범위(string first, string last, string code)
        => Assert.Equal(code, DhcpConfigRules.Validate(Config(first, last)));

    [Fact]
    public void 범위에_서버_주소가_있으면_거부한다()
        => Assert.Equal("pool-server", DhcpConfigRules.Validate(Config(server: "192.0.2.105")));

    [Theory]
    [InlineData("192.0.2.0", 24, "server")]
    [InlineData("192.0.2.255", 24, "server")]
    [InlineData("::1", 24, "server")]
    [InlineData("192.0.2.1", 31, "prefix")]
    [InlineData("192.0.2.1", 0, "prefix")]
    [InlineData("192.0.2.1", 33, "prefix")]
    public void 잘못된_서버와_접두사(string server, int prefix, string code)
        => Assert.Equal(code, DhcpConfigRules.Validate(Config(server: server, prefix: prefix)));

    [Fact]
    public void 임대_시간이_1분보다_짧으면_거부한다()
        => Assert.Equal("lease-time", DhcpConfigRules.Validate(Config() with { LeaseTime = TimeSpan.FromSeconds(59) }));

    [Fact]
    public void DNS가_IPv4가_아니면_거부한다()
        => Assert.Equal("dns", DhcpConfigRules.Validate(Config(dns: ["::1"])));

    [Theory]
    [InlineData("192.0.2.1", "reservation-server")]
    [InlineData("192.0.3.5", "reservation-subnet")]
    [InlineData("192.0.2.0", "reservation-subnet")]
    [InlineData("192.0.2.255", "reservation-subnet")]
    public void 잘못된_예약(string address, string code)
        => Assert.Equal(code, DhcpConfigRules.Validate(Config(reservations: new() { [Mac(1)] = Ip(address) })));

    [Fact]
    public void 예약_IP_중복은_거부한다()
        => Assert.Equal("reservation-duplicate", DhcpConfigRules.Validate(
            Config(reservations: new() { [Mac(1)] = Ip("192.0.2.5"), [Mac(2)] = Ip("192.0.2.5") })));

    [Fact]
    public void 범위_밖_같은_대역의_예약은_허용한다()
        => Assert.Null(DhcpConfigRules.Validate(Config(reservations: new() { [Mac(1)] = Ip("192.0.2.5") })));

    [Theory]
    [InlineData("192.0.2.1", 24, "192.0.2.100", "192.0.2.200")]
    [InlineData("10.1.2.3", 8, "10.1.2.100", "10.1.2.200")]
    [InlineData("192.0.2.120", 24, "192.0.2.121", "192.0.2.200")]
    [InlineData("192.0.2.180", 24, "192.0.2.100", "192.0.2.179")]
    [InlineData("192.0.2.1", 25, "192.0.2.2", "192.0.2.126")]
    [InlineData("192.0.2.254", 28, "192.0.2.241", "192.0.2.253")]
    [InlineData("192.0.2.1", 30, "192.0.2.2", "192.0.2.2")]
    public void 기본_설정(string server, int prefix, string first, string last)
    {
        var c = DhcpConfigRules.CreateDefault(Ip(server), prefix);
        Assert.Equal(Ip(first), c.PoolFirst);
        Assert.Equal(Ip(last), c.PoolLast);
        Assert.Equal(TimeSpan.FromHours(1), c.LeaseTime);
        Assert.False(c.SendGateway);
        Assert.Empty(c.DnsServers);
        Assert.Empty(c.Reservations);
        Assert.Null(DhcpConfigRules.Validate(c));
    }

    [Fact]
    public void 쓸_수_없는_접두사의_기본_설정은_검사에서_걸린다()
        => Assert.Equal("prefix", DhcpConfigRules.Validate(DhcpConfigRules.CreateDefault(Ip("192.0.2.1"), 32)));

    private static AdapterInfo Adapter(string? address, int prefix) => new(
        "a", "a", "a", 1, Mac(9), true, true, false, false,
        address == null ? AddressOrigin.None : AddressOrigin.Static, address == null ? null : IPAddress.Parse(address), prefix);

    [Fact]
    public void 겹치는_어댑터가_없으면_192_168_100_1()
        => Assert.Equal(Ip("192.168.100.1"), DhcpConfigRules.SuggestServer([Adapter(null, 0), Adapter("192.0.2.1", 24)]));

    [Fact]
    public void 겹치면_다음_대역()
        => Assert.Equal(Ip("192.168.102.1"), DhcpConfigRules.SuggestServer(
            [Adapter("192.168.100.7", 24), Adapter("192.168.101.200", 25)]));

    [Fact]
    public void 넓은_대역이_192_168을_덮으면_다른_사설_대역()
        => Assert.Equal(Ip("172.16.100.1"), DhcpConfigRules.SuggestServer([Adapter("192.168.1.1", 16)]));

    [Theory]
    [InlineData("10.0.16.255", null)]
    [InlineData("10.0.17.0", "pool-size")]
    public void 부여_범위는_4096개까지다(string last, string? expected)
    {
        var config = DhcpConfigRules.CreateDefault(IPAddress.Parse("10.0.0.1"), 8) with
        {
            PoolFirst = IPAddress.Parse("10.0.1.0"), PoolLast = IPAddress.Parse(last),
        };
        Assert.Equal(expected, DhcpConfigRules.Validate(config));
    }
}

public sealed class SuggestAmongAdaptersTests
{
    private static System.Net.IPAddress Ip(string text) => System.Net.IPAddress.Parse(text);

    [Fact]
    public void 이미_정한_대역을_피한다()
        => Assert.Equal(Ip("192.168.102.1"), DhcpConfigRules.SuggestServer(
            new (System.Net.IPAddress, int)[] { (Ip("192.168.100.1"), 24), (Ip("192.168.101.9"), 24) }));

    [Fact]
    public void 넓은_대역도_피한다()
        => Assert.Equal(Ip("172.16.100.1"), DhcpConfigRules.SuggestServer(
            new (System.Net.IPAddress, int)[] { (Ip("192.168.0.1"), 16) }));
}
