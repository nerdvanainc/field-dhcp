using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>외부 명령을 셸 없이 실행한다. file은 절대 경로여야 한다.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, CancellationToken cancel);
}

public sealed record CommandResult(int ExitCode, string Output, string Error);

/// <summary>명령이 실패 코드로 끝났다.</summary>
public sealed class CommandFailedException(string what, CommandResult result)
    : IOException($"{what} failed with exit code {result.ExitCode}: {(result.Error.Trim().Length > 0 ? result.Error : result.Output).Trim()}")
{
    public int ExitCode { get; } = result.ExitCode;
}

public interface IAdapterProvider : IDisposable
{
    IReadOnlyList<AdapterInfo> GetAdapters();
    event Action? Changed;
}

/// <summary>IP를 추가한 방법. 복원 방법이 여기에 달려 있다.</summary>
public enum AddressMethod { WindowsTemporary, NetworkManager, IpCommand }

public sealed record AddedAddress(IPAddress Address, int PrefixLength);

/// <summary>
/// 되돌리는 데 필요한 것. Addresses는 프로그램이 추가하는 주소이며 추가하기 <b>전에</b> 복원 파일에 기록한다.
/// PreviousConnection은 NetworkManager의 원래 연결 UUID다.
/// </summary>
public sealed record SavedAddress(
    string AdapterId, string AdapterName, AddressMethod Method, IReadOnlyList<AddedAddress> Addresses, string? PreviousConnection);

public interface IAddressConfigurator
{
    /// <summary>현재 상태를 읽기만 한다. Addresses는 비어 있으며 호출자가 추가할 주소를 채워 저장한다.</summary>
    Task<SavedAddress> CaptureAsync(AdapterInfo a, CancellationToken c);

    /// <summary>
    /// 서버 주소를 추가한다. <see cref="AddressAlreadyPresentException"/>이면 그 주소는 프로그램이 넣은 것이 아니므로
    /// 호출자는 복원 기록에서 빼야 한다.
    /// </summary>
    Task ApplyAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c);

    /// <summary>이미 되돌려진 상태에서 다시 불러도 성공한다.</summary>
    Task RestoreAsync(SavedAddress saved, CancellationToken c);

    Task AddTemporaryAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c);

    /// <summary>이 객체가 추가한 주소만 지운다. 그 밖의 주소는 조용히 둔다.</summary>
    Task RemoveTemporaryAsync(AdapterInfo a, IPAddress address, CancellationToken c);
}

/// <summary>추가하려는 주소가 어댑터에 이미 있다.</summary>
public sealed class AddressAlreadyPresentException(IPAddress address)
    : InvalidOperationException($"Address {address} is already present on the adapter");

/// <summary>다른 장비가 같은 주소를 쓰고 있다.</summary>
public sealed class AddressConflictException(IPAddress address)
    : InvalidOperationException($"Duplicate address detected: {address}");

/// <summary>복원 파일. 시험에서 실패를 흉내 낼 수 있게 인터페이스로 둔다.</summary>
public interface IRestoreStore
{
    string FilePath { get; }
    bool Exists { get; }
    /// <summary>어댑터별 항목. 파일이 없으면 비어 있다.</summary>
    IReadOnlyList<SavedAddress> Load();
    /// <summary>그 어댑터의 항목을 더하거나 바꾼다. 다른 어댑터의 항목은 남는다.</summary>
    void Save(SavedAddress saved);
    /// <summary>그 어댑터의 항목을 지운다. 마지막 항목이면 파일을 지운다.</summary>
    void Delete(string adapterId);
    /// <summary>
    /// 시간 서비스를 멈춰 둔 상태인지(설계 14장). 관리자 프로세스가 읽는 파일이라 서비스 이름은 받지 않고 참/거짓만 둔다.
    /// </summary>
    bool TimeServiceStopped { get; }
    /// <summary>항목이 없고 false면 파일을 지운다.</summary>
    void SetTimeServiceStopped(bool stopped);
    /// <summary>
    /// 방화벽 규칙을 지웠는지 확인하지 못한 어댑터. 규칙 이름과 명령은 코드에서 만들므로 ID만 둔다.
    /// 규칙을 만들지 않는 구현(시연, 시험)은 기본 동작을 쓴다.
    /// </summary>
    IReadOnlyList<string> FirewallAdapters => [];
    /// <summary>규칙을 추가하기 전에 true, 모두 지운 것을 확인한 뒤에 false. 남길 것이 없으면 파일을 지운다.</summary>
    void SetFirewallAdapter(string adapterId, bool opened) { }
    /// <summary>다른 프로세스가 서버를 돌리고 있으면 null.</summary>
    IDisposable? TryLock();
}

public interface IFirewall
{
    /// <summary>OS에 규칙을 만드는지. 안내만 하면 false이고 기록할 것이 없다.</summary>
    bool AddsRules => true;
    /// <summary>반환값은 사용자에게 보일 안내(Linux의 허용 명령). 없으면 null.</summary>
    Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c);
    /// <summary>그 어댑터의 규칙만 지운다.</summary>
    Task CloseAsync(string adapterId, CancellationToken c);
    /// <summary>시간 서버(UDP 123)를 그 대역에서만 받게 연다. 반환값은 <see cref="OpenAsync"/>와 같다.</summary>
    Task<string?> OpenTimeServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c);
    Task CloseTimeServerAsync(string adapterId, CancellationToken c);
    /// <summary>TFTP 서버(UDP 69)를 그 대역에서만 받게 연다. 반환값은 <see cref="OpenAsync"/>와 같다.</summary>
    Task<string?> OpenTftpServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c);
    Task CloseTftpServerAsync(string adapterId, CancellationToken c);
    /// <summary>강제 종료로 남은 규칙과 예전 이름의 규칙을 지운다. 그 어댑터들의 서버가 동작 중이 아닐 때만 부른다.</summary>
    Task CleanAsync(IReadOnlyList<string> adapterIds, CancellationToken c);
}

public interface IDhcpTransport : IAsyncDisposable
{
    /// <summary>선택한 어댑터로 들어온 다른 장비의 요청만 돌려준다. 한 번만 부른다.</summary>
    IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c);
    Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c);
    /// <summary>이 어댑터로 들어온 BOOTP 요청의 xid. PC 자신의 것도 포함한다. 같은 망 검사에 쓴다.</summary>
    event Action<uint>? RequestSeen;
}

public sealed record NtpDatagram(byte[] Data, IPEndPoint From);

/// <summary>어댑터 하나의 시간 서버 송수신.</summary>
public interface INtpTransport : IAsyncDisposable
{
    /// <summary>선택한 어댑터로 들어온 것만 돌려준다. 한 번만 부른다. 소켓이 고장 나면 예외로 끝난다.</summary>
    IAsyncEnumerable<NtpDatagram> ReceiveAsync(CancellationToken c);
    Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c);
}

/// <summary>UDP 123을 독점하는 OS의 시간 서비스(Windows의 W32Time).</summary>
public interface ITimeService
{
    /// <summary>123번을 쓰고 있을 수 있는 상태인지. 멈추는 중이면 끝나기를 기다려 false다.</summary>
    Task<bool> IsActiveAsync(CancellationToken c);
    /// <summary>멈출 때까지 기다린다. 제때 끝나지 않으면 TimeoutException.</summary>
    Task StopAsync(CancellationToken c);
    /// <summary>동작할 때까지 기다린다. 이미 동작 중이면 아무것도 하지 않는다.</summary>
    Task StartAsync(CancellationToken c);
}

/// <summary>Unknown은 확인하지 못한 것이며 "서버 없음"이 아니다.</summary>
public enum OtherServerStatus { NotFound, Found, Unknown }

public sealed record OtherServerResult(OtherServerStatus Status, IPAddress? Server, string? Reason);

public interface IOtherServerDetector
{
    /// <param name="xid">보낼 DISCOVER의 xid.</param>
    Task<OtherServerResult> FindAsync(AdapterInfo a, uint xid, CancellationToken c);
}

public interface IPortOwner
{
    /// <summary>"name (PID n)". 아무도 쓰지 않으면 null.</summary>
    string? Describe(int udpPort);
}

public interface IArpProbe : IDisposable
{
    /// <summary>주소에 응답하는 장비의 MAC. 없거나 확인하지 못하면 null. 500ms 안에 돌아온다.</summary>
    Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel);
}

/// <summary>어댑터 하나의 ARP 듣기. ARP만 받으며 저장하지 않는다.</summary>
public interface IArpListener : IAsyncDisposable
{
    /// <summary>이더넷 프레임. 한 번만 부른다. 수집이 끊기면 예외로 끝난다.</summary>
    IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c);
}

/// <summary>PC의 IPv4 주소 하나와 그 대역. 어댑터 종류를 가리지 않는다.</summary>
public sealed record PcSubnet(string AdapterId, string Name, IPAddress Address, int PrefixLength);
