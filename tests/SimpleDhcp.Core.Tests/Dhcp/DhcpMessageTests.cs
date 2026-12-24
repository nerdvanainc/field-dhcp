using System.Net;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Core.Tests.Dhcp;

public class DhcpMessageTests
{
    private static readonly byte[] Cookie = [99, 130, 83, 99];

    /// <summary>고정 머리부와 쿠키 뒤에 옵션 바이트를 붙인 패킷.</summary>
    private static byte[] Packet(params byte[] options)
    {
        var data = new byte[240 + options.Length];
        data[0] = 1;
        data[1] = 1;
        data[2] = 6;
        Cookie.CopyTo(data, 236);
        options.CopyTo(data, 240);
        return data;
    }

    private static DhcpMessage Parse(byte[] data)
    {
        Assert.True(DhcpMessage.TryParse(data, out var m));
        return m!;
    }

    [Fact]
    public void 정상_패킷을_만들고_다시_읽는다()
    {
        var source = new DhcpMessage
        {
            Op = 2, Xid = 0xA1B2C3D4, Secs = 7, Flags = 0x8000,
            CiAddr = IPAddress.Parse("192.0.2.2"), YiAddr = IPAddress.Parse("192.0.2.3"),
            SiAddr = IPAddress.Parse("192.0.2.4"), GiAddr = IPAddress.Parse("192.0.2.5"),
            ClientMac = new MacAddress(0x020000000001), Type = DhcpMessageType.Offer,
        };
        source.Options[1] = [255, 255, 255, 0];

        var m = Parse(source.ToBytes());

        Assert.Equal(2, m.Op);
        Assert.Equal(0xA1B2C3D4u, m.Xid);
        Assert.Equal(7, m.Secs);
        Assert.Equal(0x8000, m.Flags);
        Assert.Equal(source.CiAddr, m.CiAddr);
        Assert.Equal(source.YiAddr, m.YiAddr);
        Assert.Equal(source.SiAddr, m.SiAddr);
        Assert.Equal(source.GiAddr, m.GiAddr);
        Assert.Equal(source.ClientMac, m.ClientMac);
        Assert.Equal(DhcpMessageType.Offer, m.Type);
        Assert.Equal(new byte[] { 255, 255, 255, 0 }, m.Options[1]);
    }

    [Fact]
    public void 최소_300바이트로_채운다() => Assert.Equal(300, new DhcpMessage { Type = DhcpMessageType.Ack }.ToBytes().Length);

    [Fact]
    public void 긴_옵션은_나눠_쓰고_이어_붙여_읽는다()
    {
        var source = new DhcpMessage { Op = 1 };
        source.Options[43] = Enumerable.Range(0, 600).Select(i => (byte)i).ToArray();
        Assert.Equal(source.Options[43], Parse(source.ToBytes()).Options[43]);
    }

    [Fact]
    public void 매직_쿠키가_없으면_거부한다()
    {
        var data = Packet(255);
        data[236] = 0;
        Assert.False(DhcpMessage.TryParse(data, out var m));
        Assert.Null(m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(239)]
    public void 짧은_패킷은_거부한다(int length) => Assert.False(DhcpMessage.TryParse(Packet(255).AsSpan(0, length), out _));

    [Theory]
    [InlineData(new byte[] { 53, 5, 1 })]
    [InlineData(new byte[] { 53 })]
    public void 옵션_길이가_넘치면_거부한다(byte[] options) => Assert.False(DhcpMessage.TryParse(Packet(options), out _));

    [Fact]
    public void END가_없어도_읽는다() => Assert.Equal(DhcpMessageType.Discover, Parse(Packet(53, 1, 1)).Type);

    [Fact]
    public void PAD는_건너뛰고_END_뒤는_읽지_않는다()
    {
        var m = Parse(Packet(0, 0, 53, 1, 3, 0, 255, 12, 1, 65));
        Assert.Equal(DhcpMessageType.Request, m.Type);
        Assert.False(m.Options.ContainsKey(12));
        Assert.False(m.Options.ContainsKey(0));
    }

    [Theory]
    [InlineData(new byte[] { 255 })]
    [InlineData(new byte[] { 53, 1, 0, 255 })]
    [InlineData(new byte[] { 53, 1, 9, 255 })]
    [InlineData(new byte[] { 53, 2, 1, 1, 255 })]
    public void 알_수_없는_종류는_null이다(byte[] options) => Assert.Null(Parse(Packet(options)).Type);

    [Fact]
    public void 옵션_52가_가리키는_file과_sname을_차례로_읽고_중첩은_무시한다()
    {
        var data = Packet(52, 1, 3, 12, 1, (byte)'a', 255);
        new byte[] { 12, 1, (byte)'b', 52, 1, 3, 53, 1, 1, 255 }.CopyTo(data, 108); // file
        new byte[] { 12, 1, (byte)'c', 255 }.CopyTo(data, 44); // sname

        var m = Parse(data);

        Assert.Equal("abc"u8.ToArray(), m.Options[12]);
        Assert.Equal(DhcpMessageType.Discover, m.Type);
    }

    [Fact]
    public void 옵션_52가_없으면_file과_sname은_옵션이_아니다()
    {
        var data = Packet(255);
        new byte[] { 53, 1, 1, 255 }.CopyTo(data, 108);
        Assert.Null(Parse(data).Type);
    }

    [Fact]
    public void file_영역의_옵션이_넘치면_거부한다()
    {
        var data = Packet(52, 1, 1, 255);
        data[108] = 12;
        data[109] = 200;
        Assert.False(DhcpMessage.TryParse(data, out _));
    }

    [Fact]
    public void 같은_옵션이_반복되면_이어_붙인다()
        => Assert.Equal("abcd"u8.ToArray(), Parse(Packet(12, 2, 97, 98, 12, 2, 99, 100, 255)).Options[12]);

    [Theory]
    [InlineData(1, 6)] // htype
    [InlineData(2, 16)] // hlen
    [InlineData(2, 0)]
    public void 이더넷이_아니면_거부한다(int index, byte value)
    {
        var data = Packet(255);
        data[index] = value;
        Assert.False(DhcpMessage.TryParse(data, out _));
    }

    [Fact]
    public void 무작위_입력에도_예외를_내지_않는다()
    {
        var random = new Random(1234);
        for (var i = 0; i < 10_000; i++)
        {
            var data = new byte[random.Next(0, 600)];
            random.NextBytes(data);
            // 절반은 머리부를 맞춰 옵션 해석까지 들어가게 한다
            if (i % 2 == 0 && data.Length >= 240)
            {
                data[1] = 1;
                data[2] = 6;
                Cookie.CopyTo(data, 236);
                if (i % 4 == 0 && data.Length >= 243) new byte[] { 52, 1, 3 }.CopyTo(data, 240);
            }
            if (DhcpMessage.TryParse(data, out var m)) Assert.True(m!.ToBytes().Length >= 300);
        }
    }
}
