using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.Core.Storage;

/// <summary>손으로 고치거나 손상된 값을 쓸 수 있는 범위로 맞춘다. JSON의 null도 여기서 걸러진다.</summary>
internal static class AppDataNormalizer
{
    private const double CoordinateLimit = 100_000;
    private const int MaxHostNameLength = 63;
    private const int MaxLeaseMinutes = 7 * 24 * 60;
    private const int MaxScanConcurrency = 256;
    private const int MaxAdapterIdLength = 256;

    public static AppData Normalize(AppData data)
    {
        data.Version = 1;

        var aliases = new Dictionary<string, string>();
        foreach (var (key, value) in data.Aliases ?? new())
        {
            var alias = AliasText.Normalize(value);
            if (alias.Length > 0 && Mac(key) is { } mac) aliases[mac] = alias;
        }
        data.Aliases = aliases;

        var leases = new Dictionary<string, LeaseRecord>();
        foreach (var lease in data.Leases ?? new())
        {
            if (lease is null || Mac(lease.Mac) is not { } mac || Address(lease.Address) is not { } address) continue;
            if (leases.TryGetValue(mac, out var other) && other.GrantedAt > lease.GrantedAt) continue;
            lease.Mac = mac;
            lease.Address = address;
            var host = DeviceText.Clean(lease.HostName, MaxHostNameLength);
            lease.HostName = host.Length > 0 ? host : null;
            leases[mac] = lease;
        }
        data.Leases = leases.Values.ToList();

        // 한 IP를 두 장비에 예약하면 서버가 시작하지 못하므로 먼저 나온 것만 남긴다
        var reservations = new Dictionary<string, string>();
        var reserved = new HashSet<string>();
        foreach (var (key, value) in data.Reservations ?? new())
            if (Mac(key) is { } mac && Address(value) is { } address && reserved.Add(address))
                reservations[mac] = address;
        data.Reservations = reservations;

        Normalize(data.Settings ??= new AppSettings());
        return data;
    }

    private static void Normalize(AppSettings s)
    {
        var defaults = new AppSettings();
        if (s.Language is not ("auto" or "ko" or "en")) s.Language = defaults.Language;
        s.AdapterId ??= "";
        s.SshUser = s.SshUser is { } user && SshUser.IsValid(user) ? user : "";
        s.TerminalProgram = CommandText(s.TerminalProgram, 1024);
        s.TerminalArguments = CommandText(s.TerminalArguments, 2048);
        s.TftpFolder = s.TftpFolder is { Length: <= 1024 } folder && !folder.Any(char.IsControl) ? folder : "";
        s.BootFile = s.BootFile is { } boot && DhcpConfigRules.IsBootFile(boot) ? boot : "";
        s.ServerAddress = Address(s.ServerAddress) ?? "";
        s.PoolFirst = Address(s.PoolFirst) ?? "";
        s.PoolLast = Address(s.PoolLast) ?? "";
        if (s.PrefixLength is < 8 or > 30) s.PrefixLength = defaults.PrefixLength;
        if (s.LeaseMinutes is < 1 or > MaxLeaseMinutes) s.LeaseMinutes = defaults.LeaseMinutes;
        if (s.ScanConcurrency is < 1 or > MaxScanConcurrency) s.ScanConcurrency = defaults.ScanConcurrency;
        s.Dns = (s.Dns ?? new()).Select(Address).OfType<string>().Distinct().ToList();
        s.Ports = KnownPorts.TryParseList(s.Ports, out _) ? s.Ports.Trim() : "";
        s.StaticSubnets = (s.StaticSubnets ?? new()).Select(Subnet).OfType<string>().Distinct().ToList();
        if (s.StaticSubnets.Count == 0) s.StaticSubnets = defaults.StaticSubnets;
        s.SelectedAdapters = Last((s.SelectedAdapters ?? new()).Where(IsAdapterId).Distinct());
        var adapters = new List<AdapterSettings>();
        var ids = new HashSet<string>();
        foreach (var a in s.Adapters ?? new())
        {
            if (a is null || !IsAdapterId(a.Id) || !ids.Add(a.Id)) continue;
            a.Address = Address(a.Address) ?? "";
            a.PoolFirst = Address(a.PoolFirst) ?? "";
            a.PoolLast = Address(a.PoolLast) ?? "";
            if (a.PrefixLength is < 8 or > 30) a.PrefixLength = 24;
            adapters.Add(a);
        }
        s.Adapters = Last(adapters);
        if (!IsAdapterId(s.AdapterId)) s.AdapterId = "";
        s.Migrate();
        s.Left = Coordinate(s.Left);
        s.Top = Coordinate(s.Top);
        s.Width = Size(s.Width);
        s.Height = Size(s.Height);
    }

    private static bool IsAdapterId(string? id)
        => id is { Length: > 0 and <= MaxAdapterIdLength } && !id.Any(char.IsControl);

    private static List<T> Last<T>(IEnumerable<T> items) => items.TakeLast(AppSettings.MaxAdapters).ToList();

    private static string CommandText(string? text, int maxLength)
        => text is not null && text.Length <= maxLength && !text.Any(char.IsControl) ? text.Trim() : "";

    private static string? Mac(string? text)
        => MacAddress.TryParse(text, out var mac) && mac.IsUnicastDevice ? mac.ToString() : null;

    // IPAddress.TryParse는 "1" 같은 줄임 표기도 받으므로 네 자리 표기만 인정한다
    private static string? Address(string? text)
        => IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
           && ip.ToString() == text && !ip.Equals(IPAddress.Any) ? text : null;

    private static string? Subnet(string? text)
    {
        if (text is null || !text.EndsWith("/24", StringComparison.Ordinal) || Address(text[..^3]) is not { } address) return null;
        var network = Ipv4.ToUInt(IPAddress.Parse(address)) & Ipv4.Mask(24);
        return Ipv4.FromUInt(network) + "/24";
    }

    private static double? Coordinate(double? v) => v is { } x && Math.Abs(x) <= CoordinateLimit ? x : null;
    private static double? Size(double? v) => Coordinate(v) is > 0 and var x ? x : null;
}
