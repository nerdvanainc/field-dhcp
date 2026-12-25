using SimpleDhcp.Core.Arp;
using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Arp;

public class StaticSubnetsTests
{
    [Fact]
    public void 기본_목록은_설계의_10개이며_설정의_기본값이다()
    {
        Assert.Equal(10, StaticSubnets.Default.Count);
        Assert.Equal(StaticSubnets.Default, new AppSettings().StaticSubnets);
        Assert.True(StaticSubnets.TryParse(StaticSubnets.Default, out var networks));
        Assert.Equal("192.168.0.0", networks[0].ToString());
    }

    [Theory]
    [InlineData("192.168.5.0/24")]
    [InlineData("10.200.3.0/24")]
    [InlineData("172.16.0.0/24")]
    [InlineData("172.31.255.0/24")]
    public void 사설_24대역은_받는다(string text) => Assert.True(StaticSubnets.TryParse([text], out _));

    [Theory]
    [InlineData("192.0.2.0/24")]
    [InlineData("172.15.0.0/24")]
    [InlineData("172.32.0.0/24")]
    [InlineData("169.254.1.0/24")]
    [InlineData("192.168.1.0/16")]
    [InlineData("192.168.1.0")]
    [InlineData("192.168.1.5/24")]
    [InlineData("192.168.1/24")]
    [InlineData("")]
    [InlineData(null)]
    public void 그_밖은_거부한다(string? text) => Assert.False(StaticSubnets.TryParse([text!], out _));

    [Fact]
    public void 개수는_1에서_32까지이며_중복은_하나로_줄인다()
    {
        string[] Many(int n) => [.. Enumerable.Range(0, n).Select(i => $"10.0.{i}.0/24")];
        Assert.False(StaticSubnets.TryParse([], out _));
        Assert.True(StaticSubnets.TryParse(Many(32), out var all));
        Assert.Equal(32, all.Count);
        Assert.False(StaticSubnets.TryParse(Many(33), out _));
        Assert.True(StaticSubnets.TryParse(["10.0.0.0/24", "10.0.0.0/24"], out var one));
        Assert.Single(one);
    }
}
