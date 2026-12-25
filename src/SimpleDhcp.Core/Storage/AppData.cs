using System.Net;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Storage;

/// <summary>어댑터 하나의 설정. 빈 문자열은 "자동"이다.</summary>
public sealed class AdapterSettings
{
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";
    public int PrefixLength { get; set; } = 24;
    public string PoolFirst { get; set; } = "";
    public string PoolLast { get; set; } = "";
}

/// <summary>설정. System.Text.Json은 필드를 무시하므로 속성으로 둔다. IP는 문자열이며 빈 값은 "자동"이다.</summary>
public sealed class AppSettings
{
    /// <summary>어댑터별 설정과 고른 어댑터를 저장하는 개수 상한. 넘으면 오래 쓰지 않은 것부터 버린다.</summary>
    public const int MaxAdapters = 32;

    public string Language { get; set; } = "auto";
    /// <summary>고른 어댑터. 지금 없는 것(USB 랜)도 남겨 둔다.</summary>
    public List<string> SelectedAdapters { get; set; } = new();
    /// <summary>어댑터별 PC IP와 부여 범위. 뒤에 있는 것이 최근에 쓴 것이다.</summary>
    public List<AdapterSettings> Adapters { get; set; } = new();
    // 아래 다섯은 어댑터 하나만 쓰던 때의 설정이다. 읽어서 옮기고, 옛 실행 파일을 위해 첫째 어댑터의 값을 함께 쓴다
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
    /// <summary>DHCP 서버가 동작하는 동안 시간 서버(NTP)도 켠다.</summary>
    public bool TimeServer { get; set; }
    /// <summary>DHCP 서버가 동작하는 동안 TFTP 서버도 켠다.</summary>
    public bool Tftp { get; set; }
    /// <summary>TFTP로 내보내는 폴더. 쓸 수 있는지는 켤 때 다시 검사한다.</summary>
    public string TftpFolder { get; set; } = "";
    /// <summary>장비가 PC로 파일을 올리는 것을 허용한다.</summary>
    public bool TftpAllowWrite { get; set; }
    /// <summary>DHCP 응답에 넣을 부팅 파일 이름. 비어 있으면 넣지 않는다.</summary>
    public string BootFile { get; set; } = "";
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

    public AdapterSettings? Find(string adapterId) => Adapters.FirstOrDefault(a => a.Id == adapterId);

    /// <summary>어댑터 설정을 넣거나 바꾼다.</summary>
    public void Upsert(AdapterSettings settings)
    {
        Adapters.RemoveAll(a => a.Id == settings.Id);
        Adapters.Add(settings);
        if (Adapters.Count > MaxAdapters) Adapters.RemoveRange(0, Adapters.Count - MaxAdapters);
    }

    /// <summary>예전 설정(어댑터 하나)을 어댑터별 설정으로 옮긴다. 이미 새 형식이면 아무것도 하지 않는다.</summary>
    public void Migrate()
    {
        if (AdapterId.Length == 0) return;
        if (SelectedAdapters.Count == 0) SelectedAdapters.Add(AdapterId);
        if (Adapters.Count == 0 && (ServerAddress.Length > 0 || PoolFirst.Length > 0 || PoolLast.Length > 0))
            Adapters.Add(new AdapterSettings
            {
                Id = AdapterId, Address = ServerAddress, PrefixLength = PrefixLength, PoolFirst = PoolFirst, PoolLast = PoolLast,
            });
    }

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
