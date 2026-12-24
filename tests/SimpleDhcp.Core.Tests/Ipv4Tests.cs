using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Core.Tests;

public class Ipv4Tests
{
    [Theory]
    [InlineData(0, 0u)]
    [InlineData(24, 0xFFFFFF00u)]
    [InlineData(32, 0xFFFFFFFFu)]
    public void 마스크(int prefix, uint expected) => Assert.Equal(expected, Ipv4.Mask(prefix));

    [Fact]
    public void 정수로_바꿨다_되돌린다()
    {
        var a = IPAddress.Parse("192.0.2.1");
        Assert.Equal(0xC0000201u, Ipv4.ToUInt(a));
        Assert.Equal(a, Ipv4.FromUInt(0xC0000201u));
    }

    [Theory]
    [InlineData("192.0.2.1", 24, "192.0.2.200", 25, true)]
    [InlineData("192.0.2.1", 25, "192.0.2.200", 25, false)]
    [InlineData("10.0.0.1", 8, "10.9.9.1", 24, true)]
    public void 대역_겹침(string a, int pa, string b, int pb, bool expected)
        => Assert.Equal(expected, Ipv4.Overlaps(IPAddress.Parse(a), pa, IPAddress.Parse(b), pb));
}
