using System.Net;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Storage;

/// <summary>설정. System.Text.Json은 필드를 무시하므로 속성으로 둔다. IP는 문자열이며 빈 값은 "자동"이다.</summary>
public sealed class AppSettings
{
    public string Language { get; set; } = "auto";
    public string AdapterId { get; set; } = "";
    public string ServerAddress { get; set; } = "";
    public int PrefixLength { get; set; } = 24;
    public string PoolFirst { get; set; } = "";
    public string PoolLast { get; set; } = "";
    public int LeaseMinutes { get; set; } = 60;
    public bool SendGateway { get; set; }
    public List<string> Dns { get; set; } = new();
    /// <summary>자동 확인할 포트(KnownPorts.TryParseList 형식). 비어 있으면 기본 목록이다.</summary>
    public string Ports { get; set; } = "";
    public int ScanConcurrency { get; set; } = 64;
    /// <summary>고정 IP 장비를 찾을 때 훑는 /24 대역.</summary>
    public List<string> StaticSubnets { get; set; } = DefaultStaticSubnets();
    /// <summary>알림 창이 뜰 때 소리를 낸다.</summary>
    public bool NotifySound { get; set; } = true;
    /// <summary>SSH로 접속할 때의 사용자 이름. 비어 있으면 지정하지 않는다. 비밀번호는 저장하지 않는다.</summary>
    public string SshUser { get; set; } = "";
    /// <summary>SSH와 TELNET을 열 프로그램. 비어 있으면 자동 선택이다.</summary>
    public string TerminalProgram { get; set; } = "";
    /// <summary>직접 지정한 프로그램의 인자. {protocol}(ssh 또는 telnet), {ip}, {port}, {user}를 바꿔 넣는다.</summary>
    public string TerminalArguments { get; set; } = "";
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }

    public IReadOnlyList<int> PortList() => KnownPorts.TryParseList(Ports, out var ports) ? ports : KnownPorts.Default;

    internal static List<string> DefaultStaticSubnets() =>
    [
        "192.168.0.0/24", "192.168.1.0/24", "192.168.2.0/24", "192.168.10.0/24", "192.168.100.0/24",
        "192.168.219.0/24", "10.0.0.0/24", "10.0.1.0/24", "10.10.10.0/24", "172.16.0.0/24",
    ];
}

/// <summary>Lease의 저장 형식.</summary>
public sealed class LeaseRecord
{
    public string Mac { get; set; } = "";
    public string Address { get; set; } = "";
    public string? HostName { get; set; }
    public DateTimeOffset GrantedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    /// <summary>이 장비를 처음 본 때. 예전 저장 파일에는 없다.</summary>
    public DateTimeOffset? FirstSeenAt { get; set; }

    public static LeaseRecord From(Lease lease) => new()
    {
        Mac = lease.Mac.ToString(),
        Address = lease.Address.ToString(),
        HostName = lease.HostName,
        GrantedAt = lease.GrantedAt,
        ExpiresAt = lease.ExpiresAt,
    };

    /// <summary>JsonStore.Load를 거친 기록에만 쓴다. MAC과 IP가 잘못되면 예외다.</summary>
    public Lease ToLease() => new(
        MacAddress.TryParse(Mac, out var mac) ? mac : throw new FormatException("Invalid MAC address"),
        IPAddress.Parse(Address), HostName, GrantedAt, ExpiresAt);
}

/// <summary>저장 파일 한 개의 내용.</summary>
public sealed class AppData
{
    public int Version { get; set; } = 1;
    /// <summary>키는 MacAddress.ToString() 표기다.</summary>
    public Dictionary<string, string> Aliases { get; set; } = new();
    public List<LeaseRecord> Leases { get; set; } = new();
    /// <summary>MAC에서 예약 IP로.</summary>
    public Dictionary<string, string> Reservations { get; set; } = new();
    public AppSettings Settings { get; set; } = new();

    /// <summary>저장을 다른 스레드에서 하는 동안 원본이 바뀌어도 되게 하는 사본.</summary>
    public AppData Clone() => JsonStore.Copy(this);

    /// <summary>DhcpServerConfig에 넣을 형태. 읽지 못하는 항목은 뺀다.</summary>
    public IReadOnlyDictionary<MacAddress, IPAddress> ReservationMap()
    {
        var map = new Dictionary<MacAddress, IPAddress>();
        foreach (var (key, value) in Reservations)
            if (MacAddress.TryParse(key, out var mac) && IPAddress.TryParse(value, out var ip)) map[mac] = ip;
        return map;
    }
}
