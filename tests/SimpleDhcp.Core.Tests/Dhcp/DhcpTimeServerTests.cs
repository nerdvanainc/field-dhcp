using SimpleDhcp.Core.Dhcp;
using static SimpleDhcp.Core.Dhcp.DhcpMessageType;
using static SimpleDhcp.Core.Tests.Dhcp.DhcpTestData;
using Microsoft.Extensions.Time.Testing;

namespace SimpleDhcp.Core.Tests.Dhcp;

public class DhcpTimeServerTests
{
    private const string Server = "192.0.2.1";

    private static DhcpEngine Engine(bool timeServer)
        => new(Config() with { TimeServer = timeServer }, [], (_, _) => Task.FromResult<MacAddress?>(null), new FakeTimeProvider());

    private static async Task<DhcpMessage> Send(DhcpEngine engine, DhcpMessage message)
    {
        var reply = (await engine.HandleAsync(message, CancellationToken.None)).Reply!;
        Assert.True(DhcpMessage.TryParse(reply.ToBytes(), out var parsed));
        return parsed!;
    }

    private static void AssertTime(DhcpMessage reply) => Assert.Equal(Ip(Server).GetAddressBytes(), reply.Options[42]);

    [Fact]
    public async Task OFFER와_ACK와_INFORM_응답에_시간_서버를_넣는다()
    {
        var engine = Engine(true);
        var offer = await Send(engine, Message(Discover, Mac(1)));
        AssertTime(offer);
        AssertTime(await Send(engine, Message(Request, Mac(1), offer.YiAddr.ToString(), Server)));
        AssertTime(await Send(engine, Message(Inform, Mac(2), ciaddr: "192.0.2.50")));
        var nak = await Send(engine, Message(Request, Mac(1), "198.51.100.1"));
        Assert.False(nak.Options.ContainsKey(42));
    }

    [Fact]
    public async Task 켜지_않으면_넣지_않는다()
        => Assert.False((await Send(Engine(false), Message(Discover, Mac(1)))).Options.ContainsKey(42));

    [Fact]
    public async Task 동작_중에_끄고_켤_수_있다()
    {
        var engine = Engine(false);
        engine.SetTimeServer(true);
        AssertTime(await Send(engine, Message(Discover, Mac(1))));
        engine.SetTimeServer(false);
        Assert.False((await Send(engine, Message(Discover, Mac(1)))).Options.ContainsKey(42));
    }
}
