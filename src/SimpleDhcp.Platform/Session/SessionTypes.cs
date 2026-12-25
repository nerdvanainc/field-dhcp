using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

/// <summary>Faulted는 되돌리기가 끝나지 못해 PC에 설정이 남았을 수 있는 상태다.</summary>
public enum SessionState { Stopped, Checking, Starting, Running, Stopping, Faulted }

/// <param name="AllowUnverified">다른 DHCP 서버가 있는지 확인하지 못해도 진행한다는 사용자의 확인.</param>
/// <param name="AllowConnectedNetwork">DHCP로 주소를 받았거나 게이트웨이가 있는 어댑터에서 진행한다는 사용자의 확인.</param>
public sealed record SessionRequest(
    string AdapterId, DhcpServerConfig Config, IReadOnlyList<Lease> KnownLeases,
    bool AllowUnverified = false, bool AllowConnectedNetwork = false);

/// <summary>화면이 문구를 고를 수 있게 문장 대신 코드와 인자를 낸다.</summary>
public sealed record SessionNotice(string Code, IReadOnlyList<string> Args);
public sealed record SessionError(string Code, IReadOnlyList<string> Args);

public static class ErrorCodes
{
    public const string AlreadyRunning = "already-running", AnotherInstance = "another-instance",
        AdapterNotFound = "adapter-not-found", ConfigInvalid = "config-invalid",
        StaticAddressMismatch = "static-address-mismatch", ConnectedNetwork = "connected-network",
        OtherServer = "other-server", Unverified = "unverified", OtherServerSeen = "other-server-seen",
        RestoreFileInvalid = "restore-file-invalid", RestoreFailed = "restore-failed",
        RestoreFileDeleteFailed = "restore-file-delete-failed", SaveFailed = "save-failed",
        NoLink = "no-link", AddressConflict = "address-conflict", AddressFailed = "address-failed",
        FirewallFailed = "firewall-failed", FirewallCloseFailed = "firewall-close-failed",
        PortInUse = "port-in-use", TransportFailed = "transport-failed", StartFailed = "start-failed",
        // 아래는 화면 쪽 클라이언트가 낸다
        PkexecMissing = "pkexec-missing", HelperLaunchFailed = "helper-launch-failed",
        HelperTimeout = "helper-timeout", HelperExited = "helper-exited",
        HelperPeerRejected = "helper-peer-rejected", ProtocolError = "protocol-error",
        TooManyReservations = "too-many-reservations",
        // 어댑터 여러 개
        TooManyAdapters = "too-many-adapters", SubnetOverlap = "subnet-overlap", SameNetwork = "same-network",
        // 시간 서버. DHCP는 계속 동작한다
        TimeServiceStopFailed = "time-service-stop-failed", TimeServiceStartFailed = "time-service-start-failed",
        TimePortInUse = "time-port-in-use", TimeFirewallFailed = "time-firewall-failed",
        TimeServerFailed = "time-server-failed",
        // TFTP 서버. DHCP는 계속 동작한다
        TftpPortInUse = "tftp-port-in-use", TftpFirewallFailed = "tftp-firewall-failed",
        TftpServerFailed = "tftp-server-failed",
        // 화면 쪽이 낸다. 폴더를 쓸 수 없어 TFTP를 켜지 않았다
        TftpFolderInvalid = "tftp-folder";

    // 고정 IP 장비 찾기(설계 9장). DHCP는 계속 동작한다
    public const string ListenFailed = "listen-failed", StaticNotRunning = "static-not-running",
        FindBusy = "find-busy", FindInvalid = "find-invalid", FindFailed = "find-failed",
        ConnectInvalid = "connect-invalid", ConnectOverlap = "connect-overlap", ConnectLimit = "connect-limit",
        ConnectFailed = "connect-failed", TemporaryRemoveFailed = "temporary-remove-failed";
}

public static class NoticeCodes
{
    public const string RestoredLeftover = "restored-leftover", Restored = "restored",
        NothingToRestore = "nothing-to-restore", RestoredFirewall = "restored-firewall", Unverified = "unverified",
        AddressAlreadyPresent = "address-already-present", FirewallManual = "firewall-manual",
        LinkDown = "link-down", LinkUp = "link-up", AddressReapplied = "address-reapplied",
        AddressReapplyFailed = "address-reapply-failed", AddressMissing = "address-missing",
        TransportRecreated = "transport-recreated", TransportRecreateFailed = "transport-recreate-failed",
        SendFailed = "send-failed", PacketFailed = "packet-failed",
        TimeServiceStopped = "time-service-stopped", TimeServiceRestarted = "time-service-restarted",
        FindSkippedOverlap = "find-skipped-overlap", FindSkippedFailed = "find-skipped-failed",
        FindAnswersAll = "find-answers-all", StaticAddressAdded = "static-address-added", StaticDeviceLimit = "static-device-limit",
        // 아래는 화면 쪽 클라이언트가 낸다
        ElevationCancelled = "elevation-cancelled", RestorePending = "restore-pending";
}

/// <summary>듣기나 훑기로 찾은 고정 IP 장비. 서브넷 마스크는 알 수 없다.</summary>
public sealed record StaticDevice(MacAddress Mac, IPAddress Address);

/// <summary>
/// 훑기의 진행. 대역을 시작할 때마다 Index(1부터)/Total과 Subnet("a.b.c.0/24")을 내고,
/// 끝나면(취소와 실패 포함) Subnet이 null이고 Finished인 것을 한 번 낸다. 그때 Index는 마친 대역 수다.
/// </summary>
public sealed record FindProgress(int Index, int Total, string? Subnet, bool Finished);

/// <summary>고정 IP 장비 찾기. 듣기는 서버가 Running인 동안 저절로 한다.</summary>
public interface IStaticDiscovery
{
    /// <summary>
    /// 듣기는 같은 (어댑터, MAC, IP)를 서버가 도는 동안 한 번만 낸다.
    /// 사용자가 시작한 훑기에서 응답한 장비는 이미 낸 것도 다시 낸다(한 번의 훑기에서 한 번).
    /// </summary>
    event Action<string, StaticDevice>? StaticDeviceFound;
    event Action<string, FindProgress>? FindProgressChanged;

    /// <summary>
    /// 대역을 차례로 훑는다. 다 훑으면 true, 취소, 중지, 거부, 실패면 false다. 어댑터마다 한 번에 하나다.
    /// </summary>
    /// <param name="subnets">사설 주소의 "a.b.c.0/24" 1~32개.</param>
    Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default);
    /// <summary>그 어댑터의 훑기를 취소한다. 임시 IP를 지운 뒤의 완료는 FindStaticAsync가 알린다.</summary>
    Task CancelFindAsync(string adapterId, CancellationToken cancel = default);
    /// <summary>장비와 통신할 수 있게 같은 대역의 임시 IP를 더한다. 서버를 중지할 때 지운다. 어댑터마다 8개까지.</summary>
    /// <param name="prefix">16~30.</param>
    Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default);
}

/// <summary>
/// 화면이 서버를 다루는 창구. 같은 프로세스의 <see cref="ServerManager"/>와 권한 프로세스를 거치는 클라이언트가 같이 쓴다.
/// 이벤트는 작업 스레드에서 온다. 실패는 예외가 아니라 false와 <see cref="Error"/>로 알린다.
/// 어댑터마다 서버가 하나씩 돌며, 이벤트의 첫 인자는 어댑터 ID다. 어댑터와 관계없는 알림과 오류는 null이다.
/// </summary>
public interface IServerControl : IStaticDiscovery, IAsyncDisposable
{
    /// <summary>Stopped가 아닌 어댑터들의 상태.</summary>
    IReadOnlyDictionary<string, SessionState> States { get; }
    /// <summary>모르는 어댑터는 Stopped다.</summary>
    SessionState GetState(string adapterId);
    event Action<string, SessionState>? StateChanged;
    event Action<string, LeaseEvent>? LeaseChanged;
    /// <summary>요청 받음과 OFFER 보냄. 연결 진단용이며 빈도를 제한해서 낸다.</summary>
    event Action<string, DhcpActivity>? Activity;
    /// <summary>장비(IP)가 시각을 받아 갔다. 장비마다 빈도를 제한해서 낸다.</summary>
    event Action<string, IPAddress>? TimeServed;
    /// <summary>TFTP의 첫 요청(RRQ, WRQ). 파일은 받는 쪽이 일반 권한으로 다룬다. 횟수를 제한해서 낸다.</summary>
    event Action<string, TftpDatagram>? TftpRequested;
    event Action<string?, SessionNotice>? Notice;
    event Action<string?, SessionError>? Error;

    /// <summary>
    /// <see cref="SessionRequest.AdapterId"/>의 서버를 시작한다. 여러 시작은 부른 순서대로 하나씩 처리한다.
    /// Running이 되면 true. 거부, 실패, 취소는 되돌린 뒤 false다.
    /// </summary>
    Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default);
    /// <summary>
    /// 시작 중이면 취소하고, 동작 중이면 중지하고 복원한다. adapterId가 null이면 모든 어댑터다. cancel은 기다림만 끊는다.
    /// </summary>
    Task StopAsync(string? adapterId = null, CancellationToken cancel = default);
    /// <summary>예약 전체를 받아 어댑터마다 그 대역에 드는 것만 적용한다.</summary>
    Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default);
    /// <summary>남은 복원 파일과 방화벽 규칙을 되돌린다. 모든 어댑터가 중지 상태일 때만 된다.</summary>
    Task<bool> RestoreAsync(CancellationToken cancel = default);
}
