using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Platform;

internal static class AddressRules
{
    public const int MinPrefix = 8, MaxPrefix = 30;

    /// <summary>PC에 추가해도 되는 주소인지(IPv4 유니캐스트, 루프백 제외).</summary>
    public static bool IsAssignable(IPAddress address, int prefix)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || prefix is < MinPrefix or > MaxPrefix) return false;
        return address.GetAddressBytes()[0] is not (0 or 127 or >= 224);
    }

    public static void Require(IPAddress address, int prefix)
    {
        if (!IsAssignable(address, prefix)) throw new ArgumentException($"Address cannot be assigned: {address}/{prefix}");
    }
}
