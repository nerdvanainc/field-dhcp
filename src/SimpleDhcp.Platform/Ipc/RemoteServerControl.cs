using System.Net;
using SimpleDhcp.Core;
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

    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    // 명령을 보내는 순서를 지킨다. 시작 명령보다 중지 명령이 먼저 가면 안 된다
    private readonly SemaphoreSlim _send = new(1, 1);
    private Connection? _connection;
    private CancellationTokenSource? _connecting;
    private int _nextId;
    private bool _disposed;
    private volatile SessionState _state = SessionState.Stopped;

    public SessionState State => _state;
    public event Action<SessionState>? StateChanged;
    public event Action<LeaseEvent>? LeaseChanged;
    public event Action<DhcpActivity>? Activity;
    public event Action<SessionNotice>? Notice;
    public event Action<SessionError>? Error;

    public async Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default)
    {
        if (request.Config.Reservations.Count > IpcConvert.MaxReservations)
        {
            Fail(ErrorCodes.TooManyReservations, IpcConvert.MaxReservations.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return false;
        }
        var reply = await SendAsync(id => IpcConvert.ToCommand(id, request), launch: true, showProgress: true, cancel)
            .ConfigureAwait(false);
        if (reply is null) return false;
        using var registration = cancel.Register(() => _ = StopAsync());
        return await reply.ConfigureAwait(false);
    }

    public async Task<bool> RestoreAsync(CancellationToken cancel = default)
    {
        var reply = await SendAsync(id => new RestoreCommand(id), launch: true, showProgress: false, cancel).ConfigureAwait(false);
        return reply is not null && await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancel = default)
    {
        CancelConnecting();
        var reply = await SendAsync(id => new StopCommand(id), launch: false, showProgress: false, cancel).ConfigureAwait(false);
        if (reply is not null) await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    public async Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default)
    {
        if (reservations.Count > IpcConvert.MaxReservations)
        {
            Fail(ErrorCodes.TooManyReservations, IpcConvert.MaxReservations.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return false;
        }
        var list = IpcConvert.ToDto(reservations);
        var reply = await SendAsync(id => new SetReservationsCommand(id, list), launch: false, showProgress: false, cancel)
            .ConfigureAwait(false);
        // 연결이 없으면 다음 시작 요청에 실려 간다
        return reply is null || await reply.WaitAsync(cancel).ConfigureAwait(false);
    }

    private void CancelConnecting()
    {
        lock (_gate) _ = _connecting?.CancelAsync();
    }

    /// <summary>명령을 쓰고 응답을 기다릴 Task를 돌려준다. 보낼 곳이 없으면 null.</summary>
    private async Task<Task<bool>?> SendAsync(Func<int, IpcCommand> create, bool launch, bool showProgress, CancellationToken cancel)
    {
        await _send.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            Connection? link;
            lock (_gate) link = _connection;
            if (link is null)
            {
                if (!launch || _disposed) return null;
                link = await ConnectAsync(showProgress, cancel).ConfigureAwait(false);
                if (link is null) return null;
            }
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int id;
            lock (_gate)
            {
                if (_connection != link) return null;
                id = ++_nextId;
                link.Pending[id] = reply;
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
            _send.Release();
        }
    }

    private async Task<Connection?> ConnectAsync(bool showProgress, CancellationToken cancel)
    {
        var previous = _state;
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lock (_gate)
        {
            if (_disposed) return null;
            _connecting = connecting;
        }
        if (showProgress) SetState(SessionState.Checking);
        HelperLink result;
        try
        {
            result = await connect(connecting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetState(previous);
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
            SetState(previous);
            if (result.Error is { } error) Raise(Error, error);
            else if (!connecting.IsCancellationRequested) Tell(NoticeCodes.ElevationCancelled);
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
            Fail(ErrorCodes.ProtocolError);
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
                SetState(IpcConvert.Name<SessionState>(state.State));
                if (state.ReplyTo is not { } id) break;
                TaskCompletionSource<bool>? reply;
                lock (_gate) link.Pending.Remove(id, out reply);
                reply?.TrySetResult(state.Ok);
                break;
            case LeaseMessage lease:
                IPAddress? other = lease.OtherServer is null ? null : IpcConvert.Address(lease.OtherServer);
                Raise(LeaseChanged, new LeaseEvent(IpcConvert.Name<LeaseEventKind>(lease.Kind),
                    lease.Lease is null ? null : IpcConvert.FromDto(lease.Lease), other));
                break;
            case ActivityMessage activity:
                Raise(Activity, new DhcpActivity(IpcConvert.Name<DhcpActivityKind>(activity.Kind), IpcConvert.Mac(activity.Mac)));
                break;
            case NoticeMessage notice:
                Raise(Notice, new SessionNotice(notice.Code, Args(notice.Args)));
                break;
            case ErrorMessage error:
                Raise(Error, new SessionError(error.Code, Args(error.Args)));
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
        lock (_gate)
        {
            if (_connection == link) _connection = null;
            waiting = [.. link.Pending.Values];
            link.Pending.Clear();
        }
        if (!link.Closing)
        {
            var pending = RestorePending();
            if (_state != SessionState.Stopped || waiting.Length > 0 || pending)
            {
                // 잘못된 메시지로 끊은 것이면 이유는 이미 알렸다
                if (!violated) Fail(ErrorCodes.HelperExited);
                SetState(pending ? SessionState.Faulted : SessionState.Stopped);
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
        CancelConnecting();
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
        var reply = await SendAsync(id => new StopCommand(id), launch: false, showProgress: false, CancellationToken.None)
            .ConfigureAwait(false);
        if (reply is not null) await reply.ConfigureAwait(false);
    }

    private void SetState(SessionState state)
    {
        lock (_gate)
        {
            if (_state == state) return;
            _state = state;
        }
        Raise(StateChanged, state);
    }

    private void Tell(string code, params string[] args) => Raise(Notice, new SessionNotice(code, args));

    private void Fail(string code, params string[] args) => Raise(Error, new SessionError(code, args));

    private static void Raise<T>(Action<T>? handler, T value)
    {
        try
        {
            handler?.Invoke(value);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceError("Event handler failed: {0}", e);
        }
    }
}
