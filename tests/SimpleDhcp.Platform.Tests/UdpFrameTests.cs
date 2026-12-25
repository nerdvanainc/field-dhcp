using System.Buffers.Binary;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>Linux에서 다른 DHCP 서버를 찾을 때 직접 만들고 읽는 프레임.</summary>
public class UdpFrameTests
{
    private const int Ip = 14, Udp = Ip + 20;
    private static readonly MacAddress Own = new(0x020000000001);

    /// <summary>서버가 보낸 응답 모양의 프레임(67 → 68).</summary>
    private static byte[] Reply(byte[] payload, int options = 0, bool vlan = false)
    {
        var ip = new byte[20 + options + 8 + payload.Length];
        ip[0] = (byte)(0x40 | (5 + options / 4));
        BinaryPrimitives.WriteUInt16BigEndian(ip.AsSpan(2), (ushort)ip.Length);
        ip[9] = 17;
        IPAddress.Parse("192.0.2.9").GetAddressBytes().CopyTo(ip, 12);
        var udp = ip.AsSpan(20 + options);
        BinaryPrimitives.WriteUInt16BigEndian(udp, 67);
        BinaryPrimitives.WriteUInt16BigEndian(udp[2..], 68);
        BinaryPrimitives.WriteUInt16BigEndian(udp[4..], (ushort)(8 + payload.Length));
        payload.CopyTo(udp[8..]);
        byte[] type = vlan ? [0x81, 0, 0, 5, 8, 0] : [8, 0];
        return [.. new byte[12], .. type, .. ip];
    }

    private static bool Parse(byte[] frame, out byte[] payload)
    {
        var ok = UdpFrame.TryParseReply(frame, out var from, out var data);
        payload = data.ToArray();
        if (ok) Assert.Equal(IPAddress.Parse("192.0.2.9"), from);
        return ok;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(8, false)]
    [InlineData(0, true)]
    public void 옵션과_VLAN_태그가_있어도_읽고_뒤의_채움은_뺀다(int options, bool vlan)
    {
        Assert.True(Parse([.. Reply([1, 2, 3], options, vlan), 0, 0, 0, 0], out var payload));
        Assert.Equal([1, 2, 3], payload);
    }

    [Theory]
    [InlineData(12, 0x86)]      // IPv4가 아닌 프레임
    [InlineData(Ip, 0x65)]      // 판
    [InlineData(Ip, 0x44)]      // 머리 길이가 짧다
    [InlineData(Ip, 0x4F)]      // 머리 길이가 전체보다 길다
    [InlineData(Ip + 2, 0x7F)]  // 전체 길이가 프레임보다 길다
    [InlineData(Ip + 3, 20)]    // 전체 길이에 UDP 머리가 없다
    [InlineData(Ip + 6, 0x20)]  // 조각(뒤가 더 있음)
    [InlineData(Ip + 7, 1)]     // 조각(위치)
    [InlineData(Ip + 9, 6)]     // TCP
    [InlineData(Udp + 1, 68)]   // 출발 포트
    [InlineData(Udp + 3, 67)]   // 도착 포트
    [InlineData(Udp + 4, 0x7F)] // UDP 길이가 길다
    [InlineData(Udp + 5, 7)]    // UDP 길이가 짧다
    public void 맞지_않는_프레임은_버린다(int at, byte value)
    {
        var frame = Reply([1, 2, 3]);
        frame[at] = value;
        Assert.False(Parse(frame, out _));
    }

    [Fact]
    public void 잘린_프레임에_예외를_내지_않는다()
    {
        foreach (var frame in new[] { Reply([1, 2, 3], 8), Reply([1, 2, 3], vlan: true) })
            for (var length = 0; length < frame.Length; length++) Assert.False(Parse(frame[..length], out _));
    }

    private static ushort Sum(params byte[][] parts)
    {
        uint sum = 0;
        foreach (var part in parts)
            for (var i = 0; i < part.Length; i += 2) sum += (uint)(part[i] << 8 | (i + 1 < part.Length ? part[i + 1] : 0));
        while (sum > 0xFFFF) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)sum;
    }

    [Theory]
    [InlineData(300)]
    [InlineData(301)]
    public void 검사_요청은_주소_없이_브로드캐스트로_만든다(int size)
    {
        var payload = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
        var frame = UdpFrame.BuildRequest(Own, payload);

        Assert.Equal([255, 255, 255, 255, 255, 255], frame[..6]);
        Assert.Equal(Own, MacAddress.FromBytes(frame.AsSpan(6, 6)));
        Assert.Equal([8, 0], frame[12..14]);
        Assert.Equal([0, 0, 0, 0, 255, 255, 255, 255], frame[(Ip + 12)..Udp]);
        Assert.Equal((0, 68, 0, 67), (frame[Udp], frame[Udp + 1], frame[Udp + 2], frame[Udp + 3]));
        Assert.Equal(payload, frame[(Udp + 8)..]);
        Assert.Equal(0xFFFF, Sum(frame[Ip..Udp]));
        var segment = frame[Udp..];
        Assert.Equal(0xFFFF, Sum(frame[(Ip + 12)..Udp], [0, 17, (byte)(segment.Length >> 8), (byte)segment.Length], segment));
    }

    [Fact]
    public async Task 패킷_소켓으로_보내고_같은_xid의_OFFER를_찾는다()
    {
        var offer = new DhcpMessage { Op = 2, Xid = 77, ClientMac = Own, Type = DhcpMessageType.Offer };
        var socket = new FakePacketSocket
        {
            OnSend = sent => [sent, [1, 2, 3], Reply(offer.ToBytes())],
        };
        var detector = new OtherServerDetector(a => new LinuxProbeSocket(socket, a.Mac, a.Index), TimeSpan.FromSeconds(2));

        var result = await detector.FindAsync(Sample.Adapter("eth0"), 77, default);

        Assert.Equal((OtherServerStatus.Found, "192.0.2.9"), (result.Status, result.Server?.ToString()));
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task 패킷_소켓을_열지_못하면_확인하지_못함이다()
    {
        var detector = new OtherServerDetector(_ => throw new IOException("no permission"), TimeSpan.FromSeconds(1));
        Assert.Equal(OtherServerStatus.Unknown, (await detector.FindAsync(Sample.Adapter("eth0"), 1, default)).Status);
    }
}
