using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Arp;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Platform;

// 화면 → 권한
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(StartCommand), "start")]
[JsonDerivedType(typeof(StopCommand), "stop")]
[JsonDerivedType(typeof(SetReservationsCommand), "setReservations")]
[JsonDerivedType(typeof(RestoreCommand), "restore")]
[JsonDerivedType(typeof(FindStaticCommand), "findStatic")]
[JsonDerivedType(typeof(CancelFindCommand), "cancelFind")]
[JsonDerivedType(typeof(ConnectStaticCommand), "connectStatic")]
// 권한 → 화면
[JsonDerivedType(typeof(StateMessage), "state")]
[JsonDerivedType(typeof(ReplyMessage), "reply")]
[JsonDerivedType(typeof(LeaseMessage), "lease")]
[JsonDerivedType(typeof(NoticeMessage), "notice")]
[JsonDerivedType(typeof(ErrorMessage), "error")]
[JsonDerivedType(typeof(ActivityMessage), "activity")]
[JsonDerivedType(typeof(TimeServedMessage), "timeServed")]
[JsonDerivedType(typeof(StaticDeviceMessage), "staticDevice")]
[JsonDerivedType(typeof(FindProgressMessage), "findProgress")]
[JsonDerivedType(typeof(TftpRequestMessage), "tftpRequest")]
internal abstract record IpcMessage;

/// <summary>Id는 처리가 끝났다는 reply 메시지의 ReplyTo로 돌아온다.</summary>
internal abstract record IpcCommand(int Id) : IpcMessage;

internal sealed record ReservationDto(string Mac, string Address);
internal sealed record LeaseDto(string Mac, string Address, string? HostName, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt);

internal sealed record StartCommand(
    int Id, string AdapterId, string ServerAddress, int PrefixLength, string PoolFirst, string PoolLast, int LeaseSeconds,
    bool SendGateway, string[] Dns, ReservationDto[] Reservations, LeaseDto[] Leases,
    bool AllowUnverified, bool AllowConnectedNetwork, string? BootFile = null, bool TimeServer = false,
    bool Tftp = false) : IpcCommand(Id);
/// <summary>AdapterId가 null이면 모든 어댑터다.</summary>
internal sealed record StopCommand(int Id, string? AdapterId = null) : IpcCommand(Id);
internal sealed record SetReservationsCommand(int Id, ReservationDto[] Reservations) : IpcCommand(Id);
internal sealed record RestoreCommand(int Id) : IpcCommand(Id);
internal sealed record FindStaticCommand(int Id, string AdapterId, string[] Subnets) : IpcCommand(Id);
internal sealed record CancelFindCommand(int Id, string AdapterId) : IpcCommand(Id);
internal sealed record ConnectStaticCommand(int Id, string AdapterId, string Address, int PrefixLength) : IpcCommand(Id);

internal sealed record StateMessage(string AdapterId, string State) : IpcMessage;
internal sealed record ReplyMessage(int ReplyTo, bool Ok) : IpcMessage;
internal sealed record LeaseMessage(string AdapterId, string Kind, LeaseDto? Lease, string? OtherServer) : IpcMessage;
/// <summary>AdapterId가 null이면 어댑터와 관계없는 것이다.</summary>
internal sealed record NoticeMessage(string Code, string[] Args, string? AdapterId = null) : IpcMessage;
internal sealed record ErrorMessage(string Code, string[] Args, string? AdapterId = null) : IpcMessage;
internal sealed record ActivityMessage(string AdapterId, string Kind, string Mac) : IpcMessage;
internal sealed record TimeServedMessage(string AdapterId, string Address) : IpcMessage;
internal sealed record StaticDeviceMessage(string AdapterId, string Mac, string Address) : IpcMessage;
internal sealed record FindProgressMessage(string AdapterId, int Index, int Total, string? Subnet, bool Finished) : IpcMessage;
/// <summary>69번으로 온 첫 요청. Data는 JSON에서 base64다.</summary>
internal sealed record TftpRequestMessage(string AdapterId, string Address, int Port, byte[] Data) : IpcMessage;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(IpcMessage))]
internal sealed partial class IpcContext : JsonSerializerContext;

internal sealed class IpcProtocolException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>메시지와 내부 형식의 변환. 받은 값은 믿지 않고 여기서 모두 검사한다.</summary>
internal static class IpcConvert
{
    public const int MaxReservations = 256, MaxLeases = 256;
    private const int MaxDns = 8, MaxAdapterId = 256, MaxHostName = 63, MaxBootFile = 512, MaxSubnetText = 18;

    public static StartCommand ToCommand(int id, SessionRequest request)
    {
        var config = request.Config;
        // 최근 것부터 담고 한 메시지에 들어갈 때까지 줄인다
        var leases = request.KnownLeases.OrderByDescending(l => l.ExpiresAt).Take(MaxLeases).Select(ToDto).ToArray();
        var command = new StartCommand(id, request.AdapterId, config.ServerAddress.ToString(), config.PrefixLength,
            config.PoolFirst.ToString(), config.PoolLast.ToString(), (int)Math.Min(config.LeaseTime.TotalSeconds, int.MaxValue),
            config.SendGateway, config.DnsServers.Select(d => d.ToString()).ToArray(), ToDto(config.Reservations), leases,
            request.AllowUnverified, request.AllowConnectedNetwork, config.BootFile, config.TimeServer,
            config.Tftp);
        while (command.Leases.Length > 0 && LineChannel.Serialize(command).Length >= LineChannel.MaxMessage)
            command = command with { Leases = command.Leases[..(command.Leases.Length * 3 / 4)] };
        return command;
    }

    public static SessionRequest ToRequest(StartCommand c)
    {
        AdapterId(c.AdapterId);
        Require(c.PrefixLength is >= 0 and <= 32, "prefixLength");
        Require(c.LeaseSeconds >= 0, "leaseSeconds");
        Require(c.Dns.Length <= MaxDns, "dns");
        Require(c.Leases.Length <= MaxLeases, "leases");
        // 내용은 다른 설정처럼 DhcpConfigRules가 판정한다. 여기서는 크기만 막는다
        Require(c.BootFile is null || c.BootFile.Length <= MaxBootFile, "bootFile");
        var config = new DhcpServerConfig(Address(c.ServerAddress), c.PrefixLength, Address(c.PoolFirst), Address(c.PoolLast),
            TimeSpan.FromSeconds(c.LeaseSeconds), c.SendGateway, c.Dns.Select(Address).ToArray(), ToMap(c.Reservations))
            { BootFile = c.BootFile, TimeServer = c.TimeServer, Tftp = c.Tftp };
        return new SessionRequest(c.AdapterId, config, c.Leases.Select(FromDto).ToArray(), c.AllowUnverified, c.AllowConnectedNetwork);
    }

    public static TftpDatagram FromMessage(TftpRequestMessage m)
    {
        Require(m.Data.Length <= TftpRequestGate.MaxLength, "data");
        Require(m.Port is > 0 and <= 65535, "port");
        return new TftpDatagram(m.Data, new IPEndPoint(Address(m.Address), m.Port));
    }

    public static ReservationDto[] ToDto(IReadOnlyDictionary<MacAddress, IPAddress> map)
        => map.Select(p => new ReservationDto(p.Key.ToString(), p.Value.ToString())).ToArray();

    public static Dictionary<MacAddress, IPAddress> ToMap(ReservationDto[] list)
    {
        Require(list.Length <= MaxReservations, "reservations");
        var map = new Dictionary<MacAddress, IPAddress>();
        foreach (var item in list)
            Require(item is not null && map.TryAdd(Mac(item.Mac), Address(item.Address)), "reservations");
        return map;
    }

    public static LeaseDto ToDto(Lease lease)
    {
        // 저장 파일에서 온 긴 이름 때문에 시작이 거부되지 않게 다듬는다
        var name = lease.HostName is null ? null : new string(lease.HostName.Where(c => !char.IsControl(c)).ToArray());
        if (name?.Length > MaxHostName)
            name = name[..(char.IsHighSurrogate(name[MaxHostName - 1]) ? MaxHostName - 1 : MaxHostName)];
        return new(lease.Mac.ToString(), lease.Address.ToString(), name, lease.GrantedAt, lease.ExpiresAt);
    }

    public static Lease FromDto(LeaseDto dto)
    {
        Require(dto is not null, "lease");
        Require(dto!.HostName is null || (dto.HostName.Length <= MaxHostName && !dto.HostName.Any(char.IsControl)), "hostName");
        return new Lease(Mac(dto.Mac), Address(dto.Address), dto.HostName, dto.GrantedAt, dto.ExpiresAt);
    }

    public static string AdapterId(string? id)
    {
        Require(id is { Length: > 0 and <= MaxAdapterId }, "adapterId");
        return id!;
    }

    public static string? OptionalAdapterId(string? id) => id is null ? null : AdapterId(id);

    /// <summary>개수와 길이만 본다. 사설 /24인지는 서버가 판정해 오류 코드로 알린다.</summary>
    public static string[] Subnets(string[] subnets)
    {
        Require(subnets.Length <= StaticSubnets.MaxCount && subnets.All(IsSubnetText), "subnets");
        return subnets;
    }

    public static bool IsSubnetText(string? text) => text is { Length: <= MaxSubnetText };

    public static int Prefix(int prefix)
    {
        Require(prefix is >= 0 and <= 32, "prefixLength");
        return prefix;
    }

    public static FindProgress ToProgress(FindProgressMessage m)
    {
        Require(m.Index >= 0 && m.Index <= m.Total && m.Total <= StaticSubnets.MaxCount
            && (m.Subnet is null || IsSubnetText(m.Subnet)), "findProgress");
        return new FindProgress(m.Index, m.Total, m.Subnet, m.Finished);
    }

    /// <summary>"10.1" 같은 줄임 표기는 받지 않는다.</summary>
    public static IPAddress Address(string? text)
    {
        Require(IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork
            && address.ToString() == text, "address");
        return address!;
    }

    public static MacAddress Mac(string? text)
    {
        Require(MacAddress.TryParse(text, out var mac), "mac");
        return mac;
    }

    /// <summary>이름으로만 받는다. 숫자 문자열은 거부한다.</summary>
    public static T Name<T>(string text) where T : struct, Enum
    {
        Require(Enum.GetNames<T>().Contains(text), typeof(T).Name);
        return Enum.Parse<T>(text);
    }

    public static void Require(bool condition, string field)
    {
        if (!condition) throw new IpcProtocolException($"Invalid message field: {field}");
    }
}
