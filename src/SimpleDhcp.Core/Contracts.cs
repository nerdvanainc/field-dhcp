using System.Net;

namespace SimpleDhcp.Core;

/// <summary>어댑터의 IPv4 주소가 정해진 방법.</summary>
public enum AddressOrigin { None, Static, Dhcp, LinkLocal }

/// <summary>네트워크 어댑터 하나. 주소가 없으면 Address는 null이고 PrefixLength는 0이다.</summary>
public sealed record AdapterInfo(
    string Id, string Name, string Description, int Index, MacAddress Mac, bool IsUp, bool IsWired, bool IsVirtual,
    bool HasGateway, AddressOrigin Origin, IPAddress? Address, int PrefixLength)
{
    /// <summary>어댑터의 모든 IPv4 주소. Address는 그중 대표 하나다.</summary>
    public IReadOnlyList<IPAddress> Addresses { get; init; } = [];

    /// <summary>연결 속도(bit/s). 끊겼거나 모르면 null.</summary>
    public long? LinkSpeed { get; init; }

    public bool HasAddress(IPAddress address) => address.Equals(Address) || Addresses.Contains(address);
}

/// <summary>DHCP 서버 설정. 범위의 양 끝 주소를 포함한다.</summary>
public sealed record DhcpServerConfig(
    IPAddress ServerAddress, int PrefixLength, IPAddress PoolFirst, IPAddress PoolLast, TimeSpan LeaseTime,
    bool SendGateway, IReadOnlyList<IPAddress> DnsServers, IReadOnlyDictionary<MacAddress, IPAddress> Reservations)
{
    /// <summary>네트워크 부팅용 파일 이름. 있으면 DHCP 응답에 서버 주소와 함께 넣는다.</summary>
    public string? BootFile { get; init; }

    /// <summary>
    /// 시간 서버(설계 14장). 세션에 요청할 때는 켜라는 뜻이고, DHCP 엔진에는 123번을 실제로 연 경우에만 켠 값을 준다
    /// (응답의 옵션 42).
    /// </summary>
    public bool TimeServer { get; init; }

    /// <summary>
    /// TFTP 서버(설계 13장). 세션에 69번을 열라는 뜻이다. 엔진은 이 값을 보지 않으며, 세션이 69번을 연 동안에만
    /// <see cref="BootFile"/>을 엔진에 준다.
    /// </summary>
    public bool Tftp { get; init; }
}

/// <summary>장비에 준 IP. 만료된 뒤에도 같은 IP를 다시 주기 위해 기억한다.</summary>
public sealed record Lease(MacAddress Mac, IPAddress Address, string? HostName, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt);

/// <summary>PING 한 번의 결과. 실패면 RoundtripMs가 null이고 Error는 짧은 코드다.</summary>
public sealed record PingReply(double? RoundtripMs, string? Error);

public interface IPinger
{
    Task<PingReply> SendAsync(IPAddress address, int timeoutMs, CancellationToken cancel);
}
