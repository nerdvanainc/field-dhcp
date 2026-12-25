using System.Buffers.Binary;
using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>AF_PACKET으로 주고받는 DHCP 검사용 이더넷 프레임. IPv4와 UDP 머리를 직접 다룬다.</summary>
internal static class UdpFrame
{
    private const int Ethernet = 14, Tag = 4, IpHeader = 20, UdpHeader = 8;
    private const ushort EtherIpv4 = 0x0800, EtherVlan = 0x8100, EtherServiceVlan = 0x88A8;
    private const byte Udp = 17;
    private const ushort ServerPort = 67, ClientPort = 68;

    /// <summary>주소가 없는 클라이언트의 브로드캐스트(0.0.0.0:68 → 255.255.255.255:67).</summary>
    public static byte[] BuildRequest(MacAddress source, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[Ethernet + IpHeader + UdpHeader + payload.Length];
        frame.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 6; i++) frame[6 + i] = (byte)(source.Value >> (40 - 8 * i));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), EtherIpv4);

        var ip = frame.AsSpan(Ethernet, IpHeader);
        ip[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(ip[2..], (ushort)(frame.Length - Ethernet));
        ip[8] = 64; // TTL
        ip[9] = Udp;
        ip[16..].Fill(0xFF);
        BinaryPrimitives.WriteUInt16BigEndian(ip[10..], Checksum(ip, 0));

        var udp = frame.AsSpan(Ethernet + IpHeader);
        BinaryPrimitives.WriteUInt16BigEndian(udp, ClientPort);
        BinaryPrimitives.WriteUInt16BigEndian(udp[2..], ServerPort);
        BinaryPrimitives.WriteUInt16BigEndian(udp[4..], (ushort)udp.Length);
        payload.CopyTo(udp[UdpHeader..]);
        // 가상 헤더: 두 주소, 프로토콜, UDP 길이. 0은 "없음"이라는 뜻이라 쓰지 않는다
        var sum = Checksum(udp, Sum(ip[12..], (uint)(Udp + udp.Length)));
        BinaryPrimitives.WriteUInt16BigEndian(udp[6..], sum == 0 ? (ushort)0xFFFF : sum);
        return frame;
    }

    /// <summary>
    /// 서버가 보낸 것(67 → 68)이면 자료를 돌려준다. 조각과 길이가 맞지 않는 것은 버리며 예외를 내지 않는다.
    /// 같은 PC나 가상 장치에서 온 것은 검사합이 비어 있을 수 있어 확인하지 않는다.
    /// </summary>
    public static bool TryParseReply(ReadOnlySpan<byte> frame, out IPAddress from, out ReadOnlySpan<byte> payload)
    {
        from = IPAddress.Any;
        payload = default;
        if (frame.Length < Ethernet) return false;
        var at = Ethernet;
        var type = BinaryPrimitives.ReadUInt16BigEndian(frame[12..]);
        if (type is EtherVlan or EtherServiceVlan)
        {
            if (frame.Length < Ethernet + Tag) return false;
            type = BinaryPrimitives.ReadUInt16BigEndian(frame[16..]);
            at += Tag;
        }
        if (type != EtherIpv4) return false;

        var ip = frame[at..];
        if (ip.Length < IpHeader || ip[0] >> 4 != 4) return false;
        var header = (ip[0] & 0x0F) * 4;
        int total = BinaryPrimitives.ReadUInt16BigEndian(ip[2..]);
        if (header < IpHeader || total > ip.Length || total < header + UdpHeader) return false;
        // 뒤에 더 있거나(MF) 위치가 0이 아니면 조각이다
        if ((BinaryPrimitives.ReadUInt16BigEndian(ip[6..]) & 0x3FFF) != 0 || ip[9] != Udp) return false;

        var udp = ip[header..total];
        int length = BinaryPrimitives.ReadUInt16BigEndian(udp[4..]);
        if (BinaryPrimitives.ReadUInt16BigEndian(udp) != ServerPort || BinaryPrimitives.ReadUInt16BigEndian(udp[2..]) != ClientPort
            || length < UdpHeader || length > udp.Length) return false;
        from = new IPAddress(ip.Slice(12, 4));
        payload = udp[UdpHeader..length];
        return true;
    }

    private static uint Sum(ReadOnlySpan<byte> data, uint sum)
    {
        for (var i = 0; i < data.Length; i += 2) sum += (uint)(data[i] << 8 | (i + 1 < data.Length ? data[i + 1] : 0));
        return sum;
    }

    private static ushort Checksum(ReadOnlySpan<byte> data, uint start)
    {
        var sum = Sum(data, start);
        while (sum > 0xFFFF) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }
}
