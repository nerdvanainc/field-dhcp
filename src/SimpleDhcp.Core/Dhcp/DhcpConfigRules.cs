using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Core.Dhcp;

public static class DhcpConfigRules
{
    private const int MinPrefix = 8, MaxPrefix = 30, MaxPoolSize = 4096;
    /// <summary>file 필드 128바이트에서 끝의 0을 뺀 길이.</summary>
    private const int MaxBootFile = 127;

    /// <summary>정상이면 null, 아니면 오류 코드(화면 문구의 열쇠로 쓴다).</summary>
    public static string? Validate(DhcpServerConfig config)
    {
        var prefix = config.PrefixLength;
        if (prefix is < MinPrefix or > MaxPrefix) return "prefix";
        if (!IsIpv4(config.ServerAddress)) return "server";
        var server = Ipv4.ToUInt(config.ServerAddress);
        if (server >> 24 is 0 or 127 or >= 224 || !IsHost(server, server, prefix)) return "server";

        if (!IsIpv4(config.PoolFirst) || !IsIpv4(config.PoolLast)) return "pool-subnet";
        var first = Ipv4.ToUInt(config.PoolFirst);
        var last = Ipv4.ToUInt(config.PoolLast);
        var mask = Ipv4.Mask(prefix);
        if ((first & mask) != (server & mask) || (last & mask) != (server & mask)) return "pool-subnet";
        if (first > last) return "pool-order";
        if (!IsHost(first, server, prefix) || !IsHost(last, server, prefix)) return "pool-reserved";
        if (server >= first && server <= last) return "pool-server";
        // 요청마다 범위를 훑으므로 크기를 제한한다
        if (last - first >= MaxPoolSize) return "pool-size";

        if (config.LeaseTime < TimeSpan.FromMinutes(1) || config.LeaseTime.TotalSeconds >= uint.MaxValue) return "lease-time";
        if (!config.DnsServers.All(IsIpv4)) return "dns";
        if (config.BootFile is { } bootFile && !IsBootFile(bootFile)) return "boot-file";

        var used = new HashSet<uint>();
        foreach (var (mac, address) in config.Reservations)
        {
            if (!mac.IsUnicastDevice) return "reservation-mac";
            if (!IsIpv4(address)) return "reservation-subnet";
            var value = Ipv4.ToUInt(address);
            if (value == server) return "reservation-server";
            if (!IsHost(value, server, prefix)) return "reservation-subnet";
            if (!used.Add(value)) return "reservation-duplicate";
        }
        return null;
    }

    /// <summary>접두사가 쓸 수 없는 값이면 <see cref="Validate"/>가 거부하는 설정을 돌려준다.</summary>
    public static DhcpServerConfig CreateDefault(IPAddress server, int prefix)
    {
        var address = Ipv4.ToUInt(server);
        var first = address;
        var last = address;
        if (prefix is >= MinPrefix and <= MaxPrefix)
        {
            var mask = Ipv4.Mask(prefix);
            var low = (address & mask) + 1;
            var high = (address | ~mask) - 1;
            if (prefix <= 24)
            {
                low = (address & 0xFFFFFF00) + 100;
                high = (address & 0xFFFFFF00) + 200;
            }
            (first, last) = (low, high);
            // 서버 주소가 범위 안이면 넓은 쪽만 쓴다
            if (address >= low && address <= high)
                (first, last) = (long)address - low > (long)high - address ? (low, address - 1) : (address + 1, high);
        }
        return new DhcpServerConfig(server, prefix, Ipv4.FromUInt(first), Ipv4.FromUInt(last), TimeSpan.FromHours(1),
            false, [], new Dictionary<MacAddress, IPAddress>());
    }

    /// <summary>다른 어댑터의 대역과 겹치지 않는 /24의 .1 주소.</summary>
    public static IPAddress SuggestServer(IReadOnlyList<AdapterInfo> others)
        => SuggestServer(others.Where(a => a.Address is { } used && IsIpv4(used) && a.PrefixLength is > 0 and <= 32)
            .Select(a => (a.Address!, a.PrefixLength)).ToList());

    /// <summary>이미 쓰는 대역(PC의 어댑터와 함께 켤 어댑터)과 겹치지 않는 /24의 .1 주소.</summary>
    public static IPAddress SuggestServer(IReadOnlyList<(IPAddress Address, int Prefix)> used)
    {
        var candidates = Enumerable.Range(100, 155).Concat(Enumerable.Range(0, 100)).Select(n => $"192.168.{n}.1")
            .Append("172.16.100.1").Append("10.100.100.1")
            .Select(IPAddress.Parse);
        return candidates.FirstOrDefault(c => !used.Any(u => Ipv4.Overlaps(c, 24, u.Address, u.Prefix)))
            ?? IPAddress.Parse("192.168.100.1");
    }

    /// <summary>1~127자의 ASCII 출력 가능 문자.</summary>
    private static bool IsBootFile(string name) => name.Length is > 0 and <= MaxBootFile && name.All(c => c is >= ' ' and <= '~');

    private static bool IsIpv4(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork;

    /// <summary>server의 대역에 속하고 네트워크/브로드캐스트 주소가 아닌지.</summary>
    internal static bool IsHost(uint value, uint server, int prefix)
    {
        var mask = Ipv4.Mask(prefix);
        return (value & mask) == (server & mask) && (value & ~mask) != 0 && (value & ~mask) != ~mask;
    }
}
