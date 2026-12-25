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
        TooManyReservations = "too-many-reservations";
}

public static class NoticeCodes
{
    public const string RestoredLeftover = "restored-leftover", Restored = "restored",
        NothingToRestore = "nothing-to-restore", Unverified = "unverified",
        AddressAlreadyPresent = "address-already-present", FirewallManual = "firewall-manual",
        LinkDown = "link-down", LinkUp = "link-up", AddressReapplied = "address-reapplied",
        AddressReapplyFailed = "address-reapply-failed", AddressMissing = "address-missing",
        TransportRecreated = "transport-recreated", TransportRecreateFailed = "transport-recreate-failed",
        SendFailed = "send-failed", PacketFailed = "packet-failed",
        // 아래는 화면 쪽 클라이언트가 낸다
        ElevationCancelled = "elevation-cancelled", RestorePending = "restore-pending";
}

/// <summary>
/// 화면이 서버를 다루는 창구. 같은 프로세스의 <see cref="ServerSession"/>과 권한 프로세스를 거치는 클라이언트가 같이 쓴다.
/// 이벤트는 작업 스레드에서 온다. 실패는 예외가 아니라 false와 <see cref="Error"/>로 알린다.
/// </summary>
public interface IServerControl : IAsyncDisposable
{
    SessionState State { get; }
    event Action<SessionState>? StateChanged;
    event Action<LeaseEvent>? LeaseChanged;
    /// <summary>요청 받음과 OFFER 보냄. 연결 진단용이며 빈도를 제한해서 낸다.</summary>
    event Action<DhcpActivity>? Activity;
    event Action<SessionNotice>? Notice;
    event Action<SessionError>? Error;

    /// <summary>Running이 되면 true. 거부, 실패, 취소는 되돌린 뒤 false다.</summary>
    Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default);
    /// <summary>시작 중이면 취소하고, 동작 중이면 중지하고 복원한다. cancel은 기다림만 끊는다.</summary>
    Task StopAsync(CancellationToken cancel = default);
    Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default);
    /// <summary>남은 복원 파일과 방화벽 규칙을 되돌린다. 중지 상태에서만 된다.</summary>
    Task<bool> RestoreAsync(CancellationToken cancel = default);
}
