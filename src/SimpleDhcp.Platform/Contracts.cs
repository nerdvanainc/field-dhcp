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
    SavedAddress? Load();
    void Save(SavedAddress saved);
    void Delete();
    /// <summary>다른 프로세스가 서버를 돌리고 있으면 null.</summary>
    IDisposable? TryLock();
}

public interface IFirewall
{
    /// <summary>반환값은 사용자에게 보일 안내(Linux의 허용 명령). 없으면 null.</summary>
    Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c);
    Task CloseAsync(CancellationToken c);
}

public interface IDhcpTransport : IAsyncDisposable
{
    /// <summary>선택한 어댑터로 들어온 다른 장비의 요청만 돌려준다. 한 번만 부른다.</summary>
    IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c);
    Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c);
}

/// <summary>Unknown은 확인하지 못한 것이며 "서버 없음"이 아니다.</summary>
public enum OtherServerStatus { NotFound, Found, Unknown }

public sealed record OtherServerResult(OtherServerStatus Status, IPAddress? Server, string? Reason);

public interface IOtherServerDetector
{
    Task<OtherServerResult> FindAsync(AdapterInfo a, CancellationToken c);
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
