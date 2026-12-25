using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Arp;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

/// <summary>권한 프로세스에 접속한 결과. Stream이 없고 Error도 없으면 사용자가 거절(취소)한 것이다.</summary>
internal sealed record HelperLink(Stream? Stream, SessionError? Error);

/// <summary>
/// 화면 쪽 클라이언트. 권한 프로세스는 처음 필요할 때 띄우고 Dispose까지 같은 것을 쓴다.
/// </summary>
internal sealed class RemoteServerControl(
    Func<CancellationToken, Task<HelperLink>> connect, Func<bool> restorePending, string restorePath,
    TimeProvider time, TimeSpan stopTimeout) : IServerControl
{
    private sealed class Connection(Stream stream)
    {
        public Stream Stream { get; } = stream;
        public LineChannel Channel { get; } = new(stream);
        public CancellationTokenSource Cancel { get; } = new();
        public Dictionary<int, TaskCompletionSource<bool>> Pending { get; } = []; // _gate
        public Task Reader = Task.CompletedTask;
        public volatile bool Closing;
    }

    /// <summary>아직 권한 프로세스에 보내지 않은 시작 요청.</summary>
    private sealed class Pending(string adapterId, int failures)
    {
        public string AdapterId => adapterId;
        /// <summary>요청할 때까지 있었던 실행 실패 수.</summary>
        public int Failures => failures;
        public bool Stopped; // _gate
        /// <summary>진행 상태를 우리가 올렸으면 그 전의 상태.</summary>
        public SessionState? Previous;
    }

    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    // 명령을 보내는 순서를 지킨다. 시작 명령보다 중지 명령이 먼저 가면 안 된다
    private readonly SemaphoreSlim _send = new(1, 1);
    // 아래는 _gate
    private Connection? _connection;
    private CancellationTokenSource? _connecting;
    private readonly List<Pending> _starting = [];
    private readonly Dictionary<string, SessionState> _states = [];
    /// <summary>권한 요청 거절을 포함한 실행 실패 수. 기다리던 시작이 다시 묻지 않게 한다.</summary>
    private int _launchFailures;
    private int _nextId;
    private bool _disposed;

    public event Action<string, SessionState>? StateChanged;
    public event Action<string, LeaseEvent>? LeaseChanged;
    public event Action<string, DhcpActivity>? Activity;
    public event Action<string, IPAddress>? TimeServed;
    public event Action<string, StaticDevice>? StaticDeviceFound;
    public event Action<string, FindProgress>? FindProgressChanged;
    public event Action<string, TftpDatagram>? TftpRequested;
    public event Action<string?, SessionNotice>? Notice;
    public event Action<string?, SessionError>? Error;

    public IReadOnlyDictionary<string, SessionState> States
    {
        get { lock (_gate) return new Dictionary<string, SessionState>(_states); }
    }

    public SessionState GetState(string adapterId)
    {
        lock (_gate) return _states.GetValueOrDefault(adapterId);
    }

    public async Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default)
    {
        if (request.Config.Reservations.Count > IpcConvert.MaxReservations)
        {
            Fail(request.AdapterId, ErrorCodes.TooManyReservations,
                IpcConvert.MaxReservations.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return false;
        }
        Pending pending;
        bool launching;
        lock (_gate)
        {
            if (_disposed) return false;
            _starting.Add(pending = new Pending(request.AdapterId, _launchFailures));
            launching = _connection is null;
        }
        // 연결을 기다리는 동안에도 어댑터마다 진행 중임을 보인다
        bool first;
        lock (_gate) first = !_starting.Any(p => p != pending && p.AdapterId == request.AdapterId);
        if (launching && first)
        {
            pending.Previous = GetState(request.AdapterId);
            SetState(request.AdapterId, SessionState.Checking);
        }
        using var registration = cancel.Register(() => _ = StopAsync(request.AdapterId));
        var reply = await SendAsync(id => IpcConvert.ToCommand(id, request), launch: true, pending, cancel)
            .ConfigureAwait(false);
        return reply is not null && await reply.ConfigureAwait(false);
    }

    public async Task<bool> RestoreAsync(CancellationToken cancel = default)
    {
        var reply = await SendAsync(id => new RestoreCommand(id), launch: true, null, cancel).ConfigureAwait(false);
        if (reply is null || !await reply.WaitAsync(cancel).ConfigureAwait(false)) return false;
        // 되돌릴 것이 남지 않았다. 앞의 권한 프로세스 때의 문제 상태는 새 프로세스가 모른다
        foreach (var (id, state) in States)
            if (state == SessionState.Faulted) SetState(id, SessionState.Stopped);
        return true;
    }

    public async Task StopAsync(string? adapterId = null, CancellationToken cancel = default)
    {
        lock (_gate)
        {
            foreach (var pending in _starting)
                if (adapterId is null || pending.AdapterId == adapterId) pending.Stopped = true;
            // 기다리는 다른 시작이 있으면 권한 요청은 그대로 둔다
            if (adapterId is null || (_starting.Count > 0 && _starting.All(p => p.Stopped))) _ = _connecting?.CancelAsync();
            // 연결이 없으면 동작 중인 것도 없다. 보내지 않은 시작은 위의 표시로 그친다
            if (_connection is null) return;
        }
        var reply = await SendAsync(id => new StopCommand(id, adapterId), launch: false, null, cancel).ConfigureAwait(false);
        if (reply is not null) await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    public async Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default)
    {
        if (reservations.Count > IpcConvert.MaxReservations)
        {
            Fail(null, ErrorCodes.TooManyReservations,
                IpcConvert.MaxReservations.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return false;
        }
        var list = IpcConvert.ToDto(reservations);
        var reply = await SendAsync(id => new SetReservationsCommand(id, list), launch: false, null, cancel)
            .ConfigureAwait(false);
        // 연결이 없으면 다음 시작 요청에 실려 간다
        return reply is null || await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    public async Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
    {
        // 보내면 연결이 끊길 만한 것은 여기서 거른다
        if (subnets.Count > StaticSubnets.MaxCount || !subnets.All(IpcConvert.IsSubnetText))
        {
            Fail(adapterId, ErrorCodes.FindInvalid);
            return false;
        }
        if (cancel.IsCancellationRequested) return false;
        string[] list = [.. subnets];
        var reply = await SendAsync(id => new FindStaticCommand(id, adapterId, list), launch: false, null, CancellationToken.None)
            .ConfigureAwait(false);
        if (reply is null) return NotRunning(adapterId);
        // 훑기 명령을 보낸 뒤에 걸어야 취소가 앞서 가지 않는다
        using var registration = cancel.Register(() => _ = CancelFindAsync(adapterId));
        return await reply.ConfigureAwait(false);
    }

    public async Task CancelFindAsync(string adapterId, CancellationToken cancel = default)
    {
        var reply = await SendAsync(id => new CancelFindCommand(id, adapterId), launch: false, null, cancel).ConfigureAwait(false);
        if (reply is not null) await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    public async Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
    {
        if (device.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || prefix is < 0 or > 32)
        {
            Fail(adapterId, ErrorCodes.ConnectInvalid, device.ToString());
            return false;
        }
        var address = device.ToString();
        var reply = await SendAsync(id => new ConnectStaticCommand(id, adapterId, address, prefix), launch: false, null, cancel)
            .ConfigureAwait(false);
        return reply is null ? NotRunning(adapterId) : await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    private bool NotRunning(string adapterId)
    {
        Fail(adapterId, ErrorCodes.StaticNotRunning);
        return false;
    }

    /// <summary>명령을 쓰고 응답을 기다릴 Task를 돌려준다. 보낼 곳이 없거나 그만둔 시작이면 null.</summary>
    private async Task<Task<bool>?> SendAsync(Func<int, IpcCommand> create, bool launch, Pending? start, CancellationToken cancel)
    {
        await _send.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var sending = false;
        try
        {
            Connection? link;
            lock (_gate) link = _connection;
            if (link is null)
            {
                if (!launch) return null;
                lock (_gate)
                    // 앞의 요청에서 거절당했으면 다시 묻지 않는다
                    if (_disposed || start is { Stopped: true } || (start is not null && start.Failures != _launchFailures))
                        return null;
                // 시작의 취소는 StopAsync로 이어져 있어 여기서는 복원 명령의 것만 연결에 건다
                link = await ConnectAsync(start is null ? cancel : CancellationToken.None).ConfigureAwait(false);
                if (link is null) return null;
            }
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int id;
            lock (_gate)
            {
                if (_connection != link || start is { Stopped: true }) return null;
                id = ++_nextId;
                link.Pending[id] = reply;
                sending = true;
            }
            try
            {
                await link.Channel.WriteAsync(create(id), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // 끊김은 읽는 쪽이 알린다
                lock (_gate) link.Pending.Remove(id);
                reply.TrySetResult(false);
            }
            return reply.Task;
        }
        finally
        {
            if (start is not null)
            {
                lock (_gate) _starting.Remove(start);
                // 보내지 않고 그만두면 올려 둔 진행 상태를 되돌린다
                if (!sending && start.Previous is { } previous) SetState(start.AdapterId, previous);
            }
            _send.Release();
        }
    }

    private async Task<Connection?> ConnectAsync(CancellationToken cancel)
    {
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lock (_gate)
        {
            if (_disposed) return null;
            _connecting = connecting;
        }
        HelperLink result;
        try
        {
            result = await connect(connecting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            result = new(null, new SessionError(ErrorCodes.HelperLaunchFailed, [e.GetType().Name]));
        }
        finally
        {
            lock (_gate) _connecting = null;
        }

        if (result.Stream is null || connecting.IsCancellationRequested)
        {
            if (result.Stream is not null) await result.Stream.DisposeAsync().ConfigureAwait(false);
            if (connecting.IsCancellationRequested && result.Error is null) return null;
            lock (_gate) _launchFailures++;
            if (result.Error is { } error) Raise(Error, (string?)null, error);
            else Tell(NoticeCodes.ElevationCancelled);
            return null;
        }
        var link = new Connection(result.Stream);
        lock (_gate) _connection = link;
        link.Reader = Task.Run(() => ReadAsync(link));
        return link;
    }

    private async Task ReadAsync(Connection link)
    {
        var violated = false;
        try
        {
            while (await link.Channel.ReadAsync(link.Cancel.Token).ConfigureAwait(false) is { } message)
                Handle(link, message);
        }
        catch (IpcProtocolException e)
        {
            System.Diagnostics.Trace.TraceWarning("Protocol violation: {0}", e.Message);
            violated = true;
            Fail(null, ErrorCodes.ProtocolError);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        await link.Stream.DisposeAsync().ConfigureAwait(false);
        OnClosed(link, violated);
    }

    private void Handle(Connection link, IpcMessage message)
    {
        switch (message)
        {
            case StateMessage state:
                SetState(IpcConvert.AdapterId(state.AdapterId), IpcConvert.Name<SessionState>(state.State));
                break;
            case ReplyMessage answer:
                TaskCompletionSource<bool>? reply;
                lock (_gate) link.Pending.Remove(answer.ReplyTo, out reply);
                reply?.TrySetResult(answer.Ok);
                break;
            case LeaseMessage lease:
                IPAddress? other = lease.OtherServer is null ? null : IpcConvert.Address(lease.OtherServer);
                Raise(LeaseChanged, IpcConvert.AdapterId(lease.AdapterId), new LeaseEvent(IpcConvert.Name<LeaseEventKind>(lease.Kind),
                    lease.Lease is null ? null : IpcConvert.FromDto(lease.Lease), other));
                break;
            case ActivityMessage activity:
                Raise(Activity, IpcConvert.AdapterId(activity.AdapterId),
                    new DhcpActivity(IpcConvert.Name<DhcpActivityKind>(activity.Kind), IpcConvert.Mac(activity.Mac)));
                break;
            case TimeServedMessage served:
                Raise(TimeServed, IpcConvert.AdapterId(served.AdapterId), IpcConvert.Address(served.Address));
                break;
            case StaticDeviceMessage found:
                Raise(StaticDeviceFound, IpcConvert.AdapterId(found.AdapterId),
                    new StaticDevice(IpcConvert.Mac(found.Mac), IpcConvert.Address(found.Address)));
                break;
            case FindProgressMessage progress:
                Raise(FindProgressChanged, IpcConvert.AdapterId(progress.AdapterId), IpcConvert.ToProgress(progress));
                break;
            case TftpRequestMessage tftp:
                Raise(TftpRequested, IpcConvert.AdapterId(tftp.AdapterId), IpcConvert.FromMessage(tftp));
                break;
            case NoticeMessage notice:
                Raise(Notice, IpcConvert.OptionalAdapterId(notice.AdapterId), new SessionNotice(notice.Code, Args(notice.Args)));
                break;
            case ErrorMessage error:
                Raise(Error, IpcConvert.OptionalAdapterId(error.AdapterId), new SessionError(error.Code, Args(error.Args)));
                break;
            default:
                throw new IpcProtocolException("Unexpected message");
        }
    }

    private static string[] Args(string[] args)
    {
        IpcConvert.Require(args.All(a => a is not null), "args");
        return args;
    }

    /// <summary>우리가 닫지 않았는데 끊겼으면 권한 프로세스가 끝난 것이다.</summary>
    private void OnClosed(Connection link, bool violated)
    {
        TaskCompletionSource<bool>[] waiting;
        string[] active;
        lock (_gate)
        {
            if (_connection == link) _connection = null;
            waiting = [.. link.Pending.Values];
            link.Pending.Clear();
            active = [.. _states.Keys];
        }
        if (!link.Closing)
        {
            var pending = RestorePending();
            if (active.Length > 0 || waiting.Length > 0 || pending)
            {
                // 잘못된 메시지로 끊은 것이면 이유는 이미 알렸다
                if (!violated) Fail(null, ErrorCodes.HelperExited);
                foreach (var id in active) SetState(id, pending ? SessionState.Faulted : SessionState.Stopped);
                if (pending) Tell(NoticeCodes.RestorePending, restorePath);
            }
        }
        foreach (var reply in waiting) reply.TrySetResult(false);
    }

    private bool RestorePending()
    {
        try { return restorePending(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        lock (_gate)
        {
            foreach (var pending in _starting) pending.Stopped = true;
            _ = _connecting?.CancelAsync();
        }
        Connection? link = null;
        try
        {
            await StopAndGetAsync().WaitAsync(stopTimeout, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            System.Diagnostics.Trace.TraceWarning("The helper did not stop in time");
        }
        lock (_gate) link = _connection;
        if (link is null) return;

        // 닫으면 권한 프로세스는 남은 것을 되돌리고 끝난다
        link.Closing = true;
        await link.Cancel.CancelAsync().ConfigureAwait(false);
        await link.Reader.WaitAsync(CloseWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (RestorePending()) Tell(NoticeCodes.RestorePending, restorePath);
    }

    private async Task StopAndGetAsync()
    {
        var reply = await SendAsync(id => new StopCommand(id), launch: false, null, CancellationToken.None)
            .ConfigureAwait(false);
        if (reply is not null) await reply.ConfigureAwait(false);
    }

    private void SetState(string adapterId, SessionState state)
    {
        lock (_gate)
        {
            if (_states.GetValueOrDefault(adapterId) == state) return;
            if (state == SessionState.Stopped) _states.Remove(adapterId);
            else _states[adapterId] = state;
        }
        Raise(StateChanged, adapterId, state);
    }

    private void Tell(string code, params string[] args) => Raise(Notice, (string?)null, new SessionNotice(code, args));

    private void Fail(string? adapterId, string code, params string[] args) => Raise(Error, adapterId, new SessionError(code, args));

    private static void Raise<TId, T>(Action<TId, T>? handler, TId id, T value)
    {
        try
        {
            handler?.Invoke(id, value);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceError("Event handler failed: {0}", e);
        }
    }
}
