using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Core;

/// <summary>IPv4 주소와 대역 계산. 접두사 길이는 0~32여야 한다.</summary>
public static class Ipv4
{
    public static uint ToUInt(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("IPv4 address required", nameof(address));
        return BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
    }

    public static IPAddress FromUInt(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }

    public static uint Mask(int prefix)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(prefix);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefix, 32);
        return prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
    }

    public static bool SameSubnet(IPAddress a, IPAddress b, int prefix) => (ToUInt(a) & Mask(prefix)) == (ToUInt(b) & Mask(prefix));

    /// <summary>크기가 달라도 두 대역에 겹치는 주소가 있는지.</summary>
    public static bool Overlaps(IPAddress a, int prefixA, IPAddress b, int prefixB) => SameSubnet(a, b, Math.Min(prefixA, prefixB));
}
