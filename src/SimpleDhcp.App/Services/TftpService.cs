using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Tftp;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Services;

/// <param name="Session">어댑터를 켤 때마다 달라진다. 전송 번호는 켤 때마다 1부터다.</param>
public sealed record TftpUpdate(string AdapterId, int Session, TftpTransferEvent Transfer);

/// <summary>
/// 화면 프로세스의 TFTP. 어댑터마다 <see cref="TftpServer"/> 하나를 두고 권한 프로세스가 넘긴 요청을 맡긴다.
/// 파일은 여기서 일반 권한으로 읽고 쓴다. 서버의 알림은 작업 스레드에서 바로 받으므로 모든 멤버가 스레드에 안전하다.
/// </summary>
public sealed class TftpService : IDisposable
{
    private sealed class Entry(int session, IPAddress address, string folder, bool allowWrite)
    {
        public int Session => session;
        public IPAddress Address => address;
        public string Folder => folder;
        public bool AllowWrite => allowWrite;
        public bool Running;
        /// <summary>첫 요청 때 만든다.</summary>
        public TftpServer? Server;
        /// <summary>거절을 알린 장비.</summary>
        public readonly HashSet<IPAddress> Refused = [];
    }

    private readonly IServerControl _control;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    // 아래는 _gate
    private readonly Dictionary<string, Entry> _entries = [];
    /// <summary>어댑터별로 이 서버가 지금 IP를 준 장비.</summary>
    private readonly Dictionary<string, Dictionary<IPAddress, Lease>> _leased = [];
    /// <summary>끊는 중인 것. 끝낼 때 임시 파일이 지워지기를 기다린다.</summary>
    private readonly List<Task> _closing = [];
    private int _sessions;
    private const int MaxRefused = 64;

    public TftpService(IServerControl control, TimeProvider time)
    {
        _control = control;
        _time = time;
        control.StateChanged += OnState;
        control.LeaseChanged += OnLease;
        control.Error += OnError;
        control.TftpRequested += OnRequest;
    }

    /// <summary>작업 스레드에서 온다.</summary>
    public event Action<TftpUpdate>? Transfer;

    /// <summary>
    /// 이 프로그램이 IP를 주지 않았지만 요청을 받을 장비. 고정 IP 장비를 [연결]하는 기능이 생기면 여기에 붙인다
    /// (설계 13장). 여러 스레드에서 부른다.
    /// </summary>
    public Func<string, IPAddress, bool> IsLinkedDevice { get; set; } = (_, _) => false;

    /// <summary>TFTP를 켠 채 동작 중인 어댑터가 있다.</summary>
    public bool IsServing
    {
        get { lock (_gate) return _entries.Values.Any(e => e.Running); }
    }

    /// <summary>어댑터를 켜기 직전에 부른다. 폴더와 받기 허용은 이때의 값을 쓴다.</summary>
    /// <param name="known">앞서 준 임대. 서버를 다시 켜도 장비는 갱신할 때까지 그 주소를 쓴다.</param>
    public void Prepare(string adapterId, IPAddress server, string folder, bool allowWrite, IReadOnlyList<Lease>? known = null)
    {
        _ = ReleaseAsync(adapterId);
        lock (_gate)
        {
            var leased = _leased[adapterId] = [];
            foreach (var lease in (known ?? []).OrderBy(l => l.GrantedAt)) leased[lease.Address] = lease;
            _entries[adapterId] = new Entry(++_sessions, server, folder, allowWrite)
            {
                Running = _control.GetState(adapterId) == SessionState.Running,
            };
        }
    }

    /// <summary>그 어댑터의 전송을 끊고 임시 파일을 지운다.</summary>
    public Task ReleaseAsync(string adapterId)
    {
        lock (_gate)
        {
            if (!_entries.Remove(adapterId, out var entry) || entry.Server is not { } server) return Task.CompletedTask;
            var closing = Task.Run(() => server.DisposeAsync().AsTask());
            _closing.RemoveAll(t => t.IsCompleted);
            _closing.Add(closing);
            return closing;
        }
    }

    /// <summary>모두 끊고, 앞서 끊기 시작한 것까지 끝나기를 기다린다.</summary>
    public Task StopAllAsync()
    {
        lock (_gate)
        {
            foreach (var id in _entries.Keys.ToList()) _ = ReleaseAsync(id);
            return Task.WhenAll(_closing);
        }
    }

    /// <summary>이 어댑터에서 지금 IP를 받은 장비인지. 전송 작업들이 부른다.</summary>
    public bool IsAllowed(string adapterId, IPAddress address)
    {
        lock (_gate)
            if (_leased.TryGetValue(adapterId, out var leased) && leased.TryGetValue(address, out var lease)
                && lease.ExpiresAt > _time.GetUtcNow())
                return true;
        return IsLinkedDevice(adapterId, address);
    }

    private void OnRequest(string adapterId, TftpDatagram request)
    {
        TftpServer server;
        if (!IsAllowed(adapterId, request.From.Address))
        {
            Refuse(adapterId, request);
            return;
        }
        lock (_gate)
        {
            if (!_entries.TryGetValue(adapterId, out var entry)) return;
            if (entry.Server is null)
            {
                var session = entry.Session;
                entry.Server = new TftpServer(entry.Address, new TftpFolder(entry.Folder),
                    address => IsAllowed(adapterId, address), _time) { AllowWrite = entry.AllowWrite };
                entry.Server.TransferChanged += e => Transfer?.Invoke(new TftpUpdate(adapterId, session, e));
            }
            server = entry.Server;
        }
        // 그 사이에 끊겼으면 서버가 무시한다
        server.HandleRequest(request.Data, request.From);
    }

    /// <summary>장비에는 답하지 않지만, 왜 안 되는지 알 수 있게 전송 목록에 장비마다 한 번 보인다.</summary>
    private void Refuse(string adapterId, TftpDatagram request)
    {
        if (!TftpPacket.TryParse(request.Data, out var packet) || packet is not TftpRequest ask) return;
        TftpUpdate update;
        lock (_gate)
        {
            if (!_entries.TryGetValue(adapterId, out var entry) || entry.Refused.Count >= MaxRefused
                || !entry.Refused.Add(request.From.Address)) return;
            // 서버가 매기는 번호는 1부터라 음수는 겹치지 않는다
            update = new(adapterId, entry.Session, new TftpTransferEvent(-entry.Refused.Count, TftpTransferState.Failed,
                request.From, ask.IsWrite, ask.FileName, 0, null, TimeSpan.Zero, "not-allowed", []));
        }
        Transfer?.Invoke(update);
    }

    private void OnState(string adapterId, SessionState state)
    {
        if (state is SessionState.Checking or SessionState.Starting or SessionState.Running)
        {
            lock (_gate)
                if (_entries.TryGetValue(adapterId, out var entry)) entry.Running = state == SessionState.Running;
            return;
        }
        lock (_gate) _leased.Remove(adapterId);
        _ = ReleaseAsync(adapterId);
    }

    /// <summary>권한 쪽이 69번을 닫았다.</summary>
    private void OnError(string? adapterId, SessionError error)
    {
        if (adapterId is not null && error.Code is ErrorCodes.TftpPortInUse or ErrorCodes.TftpFirewallFailed
                or ErrorCodes.TftpServerFailed)
            _ = ReleaseAsync(adapterId);
    }

    private void OnLease(string adapterId, LeaseEvent e)
    {
        if (e.Lease is not { } lease) return;
        lock (_gate)
        {
            if (e.Kind is LeaseEventKind.Granted or LeaseEventKind.Renewed)
            {
                // 같은 장비의 앞의 주소는 어느 어댑터의 것이든 끝났다
                foreach (var other in _leased.Values)
                    foreach (var old in other.Where(p => p.Value.Mac == lease.Mac).Select(p => p.Key).ToList())
                        other.Remove(old);
                if (!_leased.TryGetValue(adapterId, out var leased)) _leased[adapterId] = leased = [];
                leased[lease.Address] = lease;
            }
            else if (e.Kind is LeaseEventKind.Released or LeaseEventKind.Declined
                && _leased.TryGetValue(adapterId, out var mine) && mine.TryGetValue(lease.Address, out var current)
                && current.Mac == lease.Mac)
                mine.Remove(lease.Address);
        }
    }

    public void Dispose()
    {
        _control.StateChanged -= OnState;
        _control.LeaseChanged -= OnLease;
        _control.Error -= OnError;
        _control.TftpRequested -= OnRequest;
        _ = StopAllAsync();
    }
}
