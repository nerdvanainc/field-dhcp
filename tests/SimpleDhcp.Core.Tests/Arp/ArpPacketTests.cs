using System.Net;
using SimpleDhcp.Core.Arp;

namespace SimpleDhcp.Core.Tests.Arp;

public class ArpPacketTests
{
    private static readonly MacAddress Device = new(0x020000000099);

    private static byte[] Frame(ushort opcode = 1, string sender = "192.0.2.10", string target = "192.0.2.1",
        ulong mac = 0x020000000099, bool vlan = false)
    {
        var bytes = new List<byte> { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 2, 0, 0, 0, 0, 0x99 };
        if (vlan) bytes.AddRange([0x81, 0x00, 0x00, 0x05]);
        bytes.AddRange([0x08, 0x06, 0, 1, 8, 0, 6, 4, (byte)(opcode >> 8), (byte)opcode]);
        for (var i = 5; i >= 0; i--) bytes.Add((byte)(mac >> (8 * i)));
        bytes.AddRange(IPAddress.Parse(sender).GetAddressBytes());
        bytes.AddRange(new byte[6]);
        bytes.AddRange(IPAddress.Parse(target).GetAddressBytes());
        return [.. bytes];
    }

    private static (MacAddress, string, bool)? Device_(byte[] frame)
        => ArpPacket.TryParse(frame, out var p) && p!.TryGetDevice(out var mac, out var ip, out var probe)
            ? (mac, ip.ToString(), probe) : null;

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public void 요청과_응답에서_보낸_쪽을_읽는다(int opcode, bool vlan)
    {
        Assert.Equal((Device, "192.0.2.10", false), Device_(Frame((ushort)opcode, vlan: vlan)));
        // 이더넷 최소 길이를 채우는 뒤의 0은 무시한다
        Assert.NotNull(Device_([.. Frame((ushort)opcode, vlan: vlan), .. new byte[18]]));
    }

    [Fact]
    public void 보낸_IP가_0이면_대상_IP가_후보다()
        => Assert.Equal((Device, "192.0.2.77", true), Device_(Frame(sender: "0.0.0.0", target: "192.0.2.77")));

    [Theory]
    [InlineData("0.1.2.3")]
    [InlineData("127.0.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    public void 장비의_주소일_수_없는_것은_버린다(string address)
    {
        Assert.Null(Device_(Frame(sender: address)));
        Assert.Null(Device_(Frame(sender: "0.0.0.0", target: address)));
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(0xFFFFFFFFFFFFUL)]
    [InlineData(0x01005E000001UL)]
    public void 장치가_아닌_MAC은_버린다(ulong mac) => Assert.Null(Device_(Frame(mac: mac)));

    [Fact]
    public void 응답의_보낸_IP가_0이면_버린다() => Assert.Null(Device_(Frame(2, sender: "0.0.0.0", target: "192.0.2.77")));

    [Theory]
    [InlineData(12, 0x00)] // EtherType
    [InlineData(15, 0x06)] // 하드웨어 종류
    [InlineData(16, 0x86)] // 프로토콜 종류
    [InlineData(18, 0x08)] // 하드웨어 주소 길이
    [InlineData(19, 0x10)] // 프로토콜 주소 길이
    [InlineData(21, 0x03)] // opcode
    public void 잘못된_필드는_실패다(int at, int value)
    {
        var frame = Frame();
        frame[at] = (byte)value;
        Assert.False(ArpPacket.TryParse(frame, out _));
    }

    [Fact]
    public void 짧거나_무작위인_입력에도_예외가_없다()
    {
        foreach (var vlan in new[] { false, true })
        {
            var frame = Frame(vlan: vlan);
            for (var length = 0; length < frame.Length; length++) Assert.False(ArpPacket.TryParse(frame.AsSpan(0, length), out _));
        }
        var twice = Frame(vlan: true).ToList();
        twice.InsertRange(12, [0x81, 0x00, 0x00, 0x06]);
        Assert.False(ArpPacket.TryParse(twice.ToArray(), out _));
        var random = new Random(1);
        for (var i = 0; i < 10_000; i++)
        {
            var data = new byte[random.Next(0, 80)];
            random.NextBytes(data);
            if (ArpPacket.TryParse(data, out var packet)) packet!.TryGetDevice(out _, out _, out _);
        }
    }

    [Fact]
    public void 충돌_확인_요청은_보낸_IP가_0이다()
    {
        var frame = ArpPacket.BuildProbe(Device, IPAddress.Parse("192.0.2.250"));
        Assert.True(ArpPacket.TryParse(frame, out var packet));
        Assert.Equal((1, Device, "0.0.0.0", "192.0.2.250"),
            (packet!.Operation, packet.SenderMac, packet.SenderIp.ToString(), packet.TargetIp.ToString()));
        Assert.All(frame.Take(6), b => Assert.Equal(0xFF, b));
    }
}
