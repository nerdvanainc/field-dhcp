using System.Text;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Dhcp;
using static SimpleDhcp.Core.Dhcp.DhcpMessageType;
using static SimpleDhcp.Core.Tests.Dhcp.DhcpTestData;

namespace SimpleDhcp.Core.Tests.Dhcp;

public class DhcpBootFileTests
{
    private const string Server = "192.0.2.1", Name = "boot/pxelinux.0";

    private static DhcpEngine Engine(string? bootFile)
        => new(Config() with { BootFile = bootFile }, [], (_, _) => Task.FromResult<MacAddress?>(null), new FakeTimeProvider());

    private static async Task<DhcpMessage> Send(DhcpEngine engine, DhcpMessage message)
    {
        var reply = (await engine.HandleAsync(message, CancellationToken.None)).Reply!;
        // 실제로 나가는 바이트로 확인한다
        Assert.True(DhcpMessage.TryParse(reply.ToBytes(), out var parsed));
        return parsed!;
    }

    private static void AssertBoot(DhcpMessage reply)
    {
        Assert.Equal(Ip(Server), reply.SiAddr);
        Assert.Equal(Server, Encoding.ASCII.GetString(reply.Options[66]));
        Assert.Equal(Name, Encoding.ASCII.GetString(reply.Options[67]));
        Assert.Equal(Name, reply.BootFile);
    }

    private static void AssertNoBoot(DhcpMessage reply)
    {
        Assert.Equal(System.Net.IPAddress.Any, reply.SiAddr);
        Assert.False(reply.Options.ContainsKey(66));
        Assert.False(reply.Options.ContainsKey(67));
        Assert.Null(reply.BootFile);
    }

    [Fact]
    public async Task OFFER와_ACK와_INFORM_응답에_부팅_정보를_넣는다()
    {
        var engine = Engine(Name);
        var offer = await Send(engine, Message(Discover, Mac(1)));
        Assert.Equal(Offer, offer.Type);
        AssertBoot(offer);
        var ack = await Send(engine, Message(Request, Mac(1), offer.YiAddr.ToString(), Server));
        Assert.Equal(Ack, ack.Type);
        AssertBoot(ack);
        AssertBoot(await Send(engine, Message(Inform, Mac(2), ciaddr: "192.0.2.50")));
    }

    [Fact]
    public async Task NAK에는_넣지_않는다()
    {
        var nak = await Send(Engine(Name), Message(Request, Mac(1), "198.51.100.1"));
        Assert.Equal(Nak, nak.Type);
        AssertNoBoot(nak);
    }

    [Fact]
    public async Task 설정하지_않으면_넣지_않는다()
        => AssertNoBoot(await Send(Engine(null), Message(Discover, Mac(1))));

    [Fact]
    public async Task 부팅_정보는_켜고_끌_수_있다()
    {
        // 세션은 69번을 실제로 연 동안에만 이름을 준다
        var engine = Engine(null);
        engine.SetBootFile(Name);
        AssertBoot(await Send(engine, Message(Discover, Mac(1))));
        engine.SetBootFile(null);
        AssertNoBoot(await Send(engine, Message(Discover, Mac(1))));
    }

    [Fact]
    public void file_필드는_127바이트와_0이다()
    {
        var name = new string('a', 127);
        var bytes = new DhcpMessage { Op = 2, ClientMac = Mac(1), BootFile = name }.ToBytes();
        Assert.Equal(name, Encoding.ASCII.GetString(bytes, 108, 127));
        Assert.Equal(0, bytes[235]);
        Assert.True(DhcpMessage.TryParse(bytes, out var parsed));
        Assert.Equal(name, parsed!.BootFile);

        bytes = new DhcpMessage { Op = 2, ClientMac = Mac(1), BootFile = new string('b', 200) }.ToBytes();
        Assert.Equal(0, bytes[235]);
        Assert.Equal(0x63, bytes[236]);
    }

    [Fact]
    public void 옵션_52로_겹쳐_쓴_file은_이름으로_읽지_않는다()
    {
        var bytes = new DhcpMessage { Op = 1, ClientMac = Mac(1) }.ToBytes();
        byte[] options = [52, 1, 1, 255];
        options.CopyTo(bytes, 240);
        byte[] overloaded = [12, 1, (byte)'h', 255];
        overloaded.CopyTo(bytes, 108);
        Assert.True(DhcpMessage.TryParse(bytes, out var parsed));
        Assert.Null(parsed!.BootFile);
        Assert.Equal("h"u8.ToArray(), parsed.Options[12]);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("pxe/boot file.0")]
    [InlineData("~!@#")]
    public void 올바른_부팅_파일_이름(string name)
        => Assert.Null(DhcpConfigRules.Validate(Config() with { BootFile = name }));

    [Theory]
    [InlineData("")]
    [InlineData("펌웨어.bin")]
    [InlineData("a\0b")]
    [InlineData("a\nb")]
    [InlineData("a\u007f")]
    public void 잘못된_부팅_파일_이름(string name)
        => Assert.Equal("boot-file", DhcpConfigRules.Validate(Config() with { BootFile = name }));

    [Fact]
    public void 길이_127까지()
    {
        Assert.Null(DhcpConfigRules.Validate(Config() with { BootFile = new string('a', 127) }));
        Assert.Equal("boot-file", DhcpConfigRules.Validate(Config() with { BootFile = new string('a', 128) }));
    }

    [Fact]
    public void 값_비교와_with_복사에_부팅_파일이_포함된다()
    {
        var plain = Config();
        var named = plain with { BootFile = "a" };
        Assert.Null(plain.BootFile);
        Assert.NotEqual(plain, named);
        Assert.Equal(named, plain with { BootFile = "a" });
        Assert.Equal("a", (named with { LeaseTime = TimeSpan.FromHours(2) }).BootFile);
    }
}
