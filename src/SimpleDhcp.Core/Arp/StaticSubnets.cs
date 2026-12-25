using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Core.Arp;

/// <summary>고정 IP 장비를 찾을 때 훑는 대역. 사설 주소의 /24만 받는다.</summary>
public static class StaticSubnets
{
    public const int MaxCount = 32;

    public static IReadOnlyList<string> Default { get; } =
    [
        "192.168.0.0/24", "192.168.1.0/24", "192.168.2.0/24", "192.168.10.0/24", "192.168.100.0/24",
        "192.168.219.0/24", "10.0.0.0/24", "10.0.1.0/24", "10.10.10.0/24", "172.16.0.0/24",
    ];

    /// <summary>"a.b.c.0/24" 목록을 네트워크 주소로 바꾼다. 하나라도 잘못되었거나 개수가 1~32를 벗어나면 false.</summary>
    public static bool TryParse(IReadOnlyList<string> subnets, out IReadOnlyList<IPAddress> networks)
    {
        networks = [];
        if (subnets.Count is 0 or > MaxCount) return false;
        var result = new List<IPAddress>();
        foreach (var text in subnets)
        {
            if (text is null || !text.EndsWith("/24", StringComparison.Ordinal)) return false;
            var host = text[..^3];
            // "192.168.1/24" 같은 줄임 표기는 받지 않는다
            if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork
                || address.ToString() != host || !IsPrivate(address) || address.GetAddressBytes()[3] != 0) return false;
            if (!result.Contains(address)) result.Add(address);
        }
        networks = result;
        return true;
    }

    /// <summary>RFC 1918 사설 주소.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));
    }
}
