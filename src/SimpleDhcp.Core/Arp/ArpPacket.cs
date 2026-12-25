using System.Buffers.Binary;
using System.Net;

namespace SimpleDhcp.Core.Arp;

/// <summary>이더넷 프레임에 든 IPv4 ARP(설계 9장). VLAN 태그는 한 겹까지 읽는다.</summary>
public sealed record ArpPacket(ushort Operation, MacAddress SenderMac, IPAddress SenderIp, IPAddress TargetIp)
{
    private const ushort EtherArp = 0x0806, EtherVlan = 0x8100, EtherServiceVlan = 0x88A8;
    private const ushort Request = 1, Reply = 2;
    private const int Header = 14, Tag = 4, Body = 28;

    /// <summary>어떤 입력에도 예외를 내지 않는다. 뒤에 붙은 채움 바이트는 무시한다.</summary>
    public static bool TryParse(ReadOnlySpan<byte> frame, out ArpPacket? packet)
    {
        packet = null;
        if (frame.Length < Header + Body) return false;
        var at = Header;
        var type = BinaryPrimitives.ReadUInt16BigEndian(frame[12..]);
        if (type is EtherVlan or EtherServiceVlan)
        {
            if (frame.Length < Header + Tag + Body) return false;
            type = BinaryPrimitives.ReadUInt16BigEndian(frame[16..]);
            at += Tag;
        }
        if (type != EtherArp) return false;
        var arp = frame[at..];
        // 이더넷(1), IPv4(0x0800), 주소 길이 6과 4
        if (BinaryPrimitives.ReadUInt16BigEndian(arp) != 1 || BinaryPrimitives.ReadUInt16BigEndian(arp[2..]) != 0x0800
            || arp[4] != 6 || arp[5] != 4) return false;
        var operation = BinaryPrimitives.ReadUInt16BigEndian(arp[6..]);
        if (operation is not (Request or Reply)) return false;
        packet = new ArpPacket(operation, MacAddress.FromBytes(arp.Slice(8, 6)),
            new IPAddress(arp.Slice(14, 4)), new IPAddress(arp.Slice(24, 4)));
        return true;
    }

    /// <summary>
    /// 이 패킷이 알려 주는 장비. 보낸 IP가 0.0.0.0인 요청은 주소 충돌 확인이므로 대상 IP가 후보이고 probe가 true다.
    /// 장치를 가리키지 않는 MAC과 장비가 가질 수 없는 IP는 false다.
    /// </summary>
    public bool TryGetDevice(out MacAddress mac, out IPAddress address, out bool probe)
    {
        mac = SenderMac;
        probe = SenderIp.Equals(IPAddress.Any);
        address = probe ? TargetIp : SenderIp;
        if (probe && Operation != Request) return false;
        return mac.IsUnicastDevice && IsDeviceAddress(address);
    }

    /// <summary>0, 루프백, 멀티캐스트, 브로드캐스트가 아닌 IPv4 주소.</summary>
    public static bool IsDeviceAddress(IPAddress address)
        => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
           && address.GetAddressBytes()[0] is not (0 or 127 or >= 224);

    /// <summary>주소 충돌 확인용 브로드캐스트 요청(보낸 IP 0.0.0.0).</summary>
    public static byte[] BuildProbe(MacAddress source, IPAddress target) => BuildRequest(source, IPAddress.Any, target);

    /// <summary>브로드캐스트 ARP 요청.</summary>
    public static byte[] BuildRequest(MacAddress source, IPAddress sender, IPAddress target)
    {
        var frame = new byte[60];
        frame.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 6; i++) frame[6 + i] = frame[22 + i] = (byte)(source.Value >> (40 - 8 * i));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), EtherArp);
        ReadOnlySpan<byte> fixedPart = [0, 1, 8, 0, 6, 4, 0, (byte)Request];
        fixedPart.CopyTo(frame.AsSpan(Header));
        sender.GetAddressBytes().CopyTo(frame, Header + 14);
        target.GetAddressBytes().CopyTo(frame, Header + 24);
        return frame;
    }
}
