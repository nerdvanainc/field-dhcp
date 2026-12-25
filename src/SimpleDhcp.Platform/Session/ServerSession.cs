using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Diagnostics;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

/// <summary>ServerSession이 쓰는 것 전부. 시험에서는 가짜를 넣는다.</summary>
public sealed record SessionDependencies(
    IAdapterProvider Adapters, IAddressConfigurator Addresses, IFirewall Firewall, IOtherServerDetector OtherServers,
    IPortOwner PortOwner, IRestoreStore Restore,
    Func<AdapterInfo, IPAddress, IDhcpTransport> CreateTransport,
    Func<AdapterInfo, IPAddress, IArpProbe> CreateArpProbe,
    TimeProvider Time);

/// <summary>
/// 검사 → 저장 → IP 적용 → 방화벽 → 수신의 순서와 되돌리기를 맡는다.
/// 되돌리기는 취소하지 않으며, 한 단계가 실패해도 나머지를 계속한다. Dispose는 중지와 복원을 마친 뒤 끝난다.
/// </summary>
public sealed class ServerSession(SessionDependencies deps) : IServerControl
{
    private const int ServerPort = 67;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);

    /// <summary>시작부터 되돌리기가 끝날 때까지의 상태 하나.</summary>
    private sealed class Run(SessionRequest request, CancellationTokenSource start, TimeProvider time)
    {
        public ActivityThrottle Throttle { get; } = new(time);
        public SessionRequest Request { get; } = request;
        public CancellationTokenSource Start { get; } = start;
        public IReadOnlyDictionary<MacAddress, IPAddress> Reservations = request.Config.Reservations; // _gate
        public DhcpEngine? Engine;

        public IDisposable? Lock;
        public AdapterInfo Adapter = null!;
        public bool UseExisting;
        /// <summary>프로그램이 주소를 넣었는지. 넣은 주소만 다시 넣고 되돌린다.</summary>
        public bool Owned;
        public SavedAddress? Saved;
        public bool FirewallOpened;
        public bool Running;

        public int Index;
        public IDhcpTransport? Transport;
        public IArpProbe? Probe;
        public CancellationTokenSource? PumpCancel;
        public Task? Pump;
        public volatile bool Halted;

        public CancellationTokenSource Monitor { get; } = new();
        public SemaphoreSlim Changed { get; } = new(0, 1);
        public Task? Supervisor;
        public bool LinkDown, AddressLost, TransportLost;
        /// <summary>되돌리기까지 끝났다.</summary>
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>오류 코드를 들고 시작을 끝내는 예외.</summary>
    private sealed class Failure(string code, params string[] args) : Exception(code)
    {
        public SessionError Error { get; } = new(code, args);
        /// <summary>PC에 설정이 남았을 수 있다.</summary>
        public bool Faulted { get; init; }
    }

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _operation = new(1, 1);
    private Run? _current;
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
        Run? run = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_current is null)
                _current = run = new Run(request, CancellationTokenSource.CreateLinkedTokenSource(cancel), deps.Time);
        }
        if (run is null)
        {
            Fail(ErrorCodes.AlreadyRunning);
            return false;
        }

        // 여기까지는 곧바로 중지를 부를 수 있게 동기로 하고, 나머지는 호출자를 막지 않는다
        await Task.Yield();
        await _operation.WaitAsync().ConfigureAwait(false);
        var token = run.Start.Token;
        try
        {
            SetState(SessionState.Checking);
            token.ThrowIfCancellationRequested();
            run.Lock = deps.Restore.TryLock() ?? throw new Failure(ErrorCodes.AnotherInstance);
            await CheckAsync(run, token).ConfigureAwait(false);
            SetState(SessionState.Starting);
            await ApplyAsync(run, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            run.Running = true;
            SetState(SessionState.Running);
            StartPump(run);
            deps.Adapters.Changed += OnAdaptersChanged;
            run.Supervisor = Task.Run(() => SuperviseAsync(run));
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await EndAsync(run, faulted: false).ConfigureAwait(false);
            return false;
        }
        catch (Failure e)
        {
            Raise(Error, e.Error);
            await EndAsync(run, e.Faulted).ConfigureAwait(false);
            return false;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.StartFailed, Reason(e));
            await EndAsync(run, faulted: false).ConfigureAwait(false);
            return false;
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task CheckAsync(Run run, CancellationToken token)
    {
        if (deps.Restore.Exists)
        {
            var restored = await RestoreSavedAsync().ConfigureAwait(false);
            Tell(NoticeCodes.RestoredLeftover, restored);
            token.ThrowIfCancellationRequested();
        }

        var request = run.Request;
        var config = request.Config;
        var adapter = deps.Adapters.GetAdapters().FirstOrDefault(a => a.Id == request.AdapterId)
            ?? throw new Failure(ErrorCodes.AdapterNotFound, request.AdapterId);
        run.Adapter = adapter;
        if (DhcpConfigRules.Validate(config) is { } invalid) throw new Failure(ErrorCodes.ConfigInvalid, invalid);

        var server = config.ServerAddress;
        run.UseExisting = adapter.HasAddress(server);
        var primaryStatic = adapter.Origin == AddressOrigin.Static && adapter.Address is not null;
        if (primaryStatic && (!run.UseExisting || (server.Equals(adapter.Address) && adapter.PrefixLength != config.PrefixLength)))
            throw new Failure(ErrorCodes.StaticAddressMismatch, adapter.Address!.ToString(),
                adapter.PrefixLength.ToString(CultureInfo.InvariantCulture));

        var dhcp = adapter.Origin == AddressOrigin.Dhcp;
        if ((dhcp || adapter.HasGateway) && !request.AllowConnectedNetwork)
            throw new Failure(ErrorCodes.ConnectedNetwork, Flag(dhcp), Flag(adapter.HasGateway));

        OtherServerResult found;
        try
        {
            found = await deps.OtherServers.FindAsync(adapter, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            found = new(OtherServerStatus.Unknown, null, Reason(e));
        }
        token.ThrowIfCancellationRequested();
        if (found.Status == OtherServerStatus.Found)
            throw new Failure(ErrorCodes.OtherServer, found.Server?.ToString() ?? "");
        if (found.Status == OtherServerStatus.Unknown)
        {
            var reason = Ascii(found.Reason ?? "");
            if (!request.AllowUnverified) throw new Failure(ErrorCodes.Unverified, reason);
            Tell(NoticeCodes.Unverified, reason);
        }
    }

    private async Task ApplyAsync(Run run, CancellationToken token)
    {
        var server = run.Request.Config.ServerAddress;
        var prefix = run.Request.Config.PrefixLength;
        if (!run.UseExisting) await AddAddressAsync(run, server, prefix, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        // 일부만 추가되고 실패할 수 있어 부르기 전에 표시한다
        run.FirewallOpened = true;
        try
        {
            if (await deps.Firewall.OpenAsync(run.Adapter, server, token).ConfigureAwait(false) is { } guidance)
                Tell(NoticeCodes.FirewallManual, guidance);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            throw new Failure(ErrorCodes.FirewallFailed, Reason(e));
        }
        token.ThrowIfCancellationRequested();

        var adapter = FindAdapter(run) ?? run.Adapter;
        try
        {
            OpenTransport(run, adapter);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new Failure(ErrorCodes.PortInUse, ServerPort.ToString(CultureInfo.InvariantCulture), DescribeOwner());
        }
        catch (Exception e)
        {
            throw new Failure(ErrorCodes.TransportFailed, Reason(e));
        }

        lock (_gate)
            run.Engine = new DhcpEngine(run.Request.Config with { Reservations = run.Reservations }, run.Request.KnownLeases,
                (address, c) => run.Probe?.ProbeAsync(address, c) ?? Task.FromResult<MacAddress?>(null), deps.Time);
    }

    /// <summary>주소는 추가하기 전에 복원 파일에 적는다. 도중에 꺼져도 지울 수 있어야 한다.</summary>
    private async Task AddAddressAsync(Run run, IPAddress server, int prefix, CancellationToken token)
    {
        SavedAddress saved;
        try
        {
            saved = await deps.Addresses.CaptureAsync(run.Adapter, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            throw new Failure(ErrorCodes.AddressFailed, Reason(e));
        }
        token.ThrowIfCancellationRequested();
        saved = saved with { Addresses = [new AddedAddress(server, prefix)] };
        Save(saved);
        run.Saved = saved;

        try
        {
            await deps.Addresses.ApplyAsync(run.Adapter, server, prefix, token).ConfigureAwait(false);
            run.Owned = true;
        }
        catch (AddressAlreadyPresentException)
        {
            // 우리가 넣은 주소가 아니다. 기록에 남기면 복원이 남의 주소를 지운다
            run.Saved = saved with { Addresses = [] };
            Save(run.Saved);
            Tell(NoticeCodes.AddressAlreadyPresent, server.ToString());
        }
        catch (AddressConflictException)
        {
            throw new Failure(ErrorCodes.AddressConflict, server.ToString());
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            if (FindAdapter(run) is { IsUp: false } down) throw new Failure(ErrorCodes.NoLink, down.Name);
            throw new Failure(ErrorCodes.AddressFailed, Reason(e));
        }
    }

    private void Save(SavedAddress saved)
    {
        try
        {
            deps.Restore.Save(saved);
        }
        catch (Exception e)
        {
            // 반쯤 남은 기록이 다음 실행에서 남의 주소를 지우지 않게 한다
            try { deps.Restore.Delete(); }
            catch (Exception x) { System.Diagnostics.Trace.TraceWarning("Cannot delete the restore file: {0}", x.Message); }
            throw new Failure(ErrorCodes.SaveFailed, Reason(e));
        }
    }

    /// <summary>남은 복원 파일을 되돌리고 어댑터 이름을 돌려준다.</summary>
    private async Task<string> RestoreSavedAsync()
    {
        SavedAddress? saved;
        try
        {
            saved = deps.Restore.Load();
        }
        catch (Exception e)
        {
            throw new Failure(ErrorCodes.RestoreFileInvalid, Reason(e), deps.Restore.FilePath) { Faulted = true };
        }
        if (saved is null) return "";
        try
        {
            await deps.Addresses.RestoreAsync(saved, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw new Failure(ErrorCodes.RestoreFailed, Reason(e)) { Faulted = true };
        }
        try
        {
            deps.Restore.Delete();
        }
        catch (Exception e)
        {
            throw new Failure(ErrorCodes.RestoreFileDeleteFailed, Reason(e)) { Faulted = true };
        }
        return saved.AdapterName;
    }

    private AdapterInfo? FindAdapter(Run run)
    {
        try
        {
            return deps.Adapters.GetAdapters().FirstOrDefault(a => a.Id == run.Request.AdapterId);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot list adapters: {0}", e.Message);
            return null;
        }
    }

    private string DescribeOwner()
    {
        try { return deps.PortOwner.Describe(ServerPort) ?? ""; }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot find the port owner: {0}", e.Message);
            return "";
        }
    }

    private void OpenTransport(Run run, AdapterInfo adapter)
    {
        var server = run.Request.Config.ServerAddress;
        run.Transport = deps.CreateTransport(adapter, server);
        run.Probe = deps.CreateArpProbe(adapter, server);
        run.Index = adapter.Index;
    }

    private void StartPump(Run run)
    {
        var cancel = new CancellationTokenSource();
        var transport = run.Transport!;
        run.PumpCancel = cancel;
        run.Pump = Task.Run(() => PumpAsync(run, transport, cancel.Token));
    }

    /// <summary>패킷을 하나씩 처리한다. 한 패킷의 오류는 그 패킷에서 끝낸다.</summary>
    private async Task PumpAsync(Run run, IDhcpTransport transport, CancellationToken token)
    {
        await foreach (var data in transport.ReceiveAsync(token).ConfigureAwait(false))
        {
            if (run.Halted) continue;
            try
            {
                if (!DhcpMessage.TryParse(data, out var message)) continue;
                ReportRequest(run, message!);
                var outcome = await run.Engine!.HandleAsync(message!, token).ConfigureAwait(false);
                if (outcome is { Reply: { } reply, Destination: { } destination })
                {
                    try
                    {
                        await transport.SendAsync(reply.ToBytes(), destination, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        // 장비가 받지 못했으므로 부여를 알리지 않는다. 장비는 다시 요청한다
                        Tell(NoticeCodes.SendFailed, Reason(e));
                        continue;
                    }
                    if (reply.Type == DhcpMessageType.Offer) Report(run, new(DhcpActivityKind.Offer, reply.ClientMac));
                }
                if (outcome.Event is not { } leaseEvent) continue;
                // 가득 찬 범위에는 DISCOVER마다 생긴다
                if (leaseEvent.Kind == LeaseEventKind.PoolExhausted && !run.Throttle.AllowPoolExhausted()) continue;
                if (leaseEvent.Kind == LeaseEventKind.OtherServerSeen)
                {
                    run.Halted = true;
                    Raise(LeaseChanged, leaseEvent);
                    Fail(ErrorCodes.OtherServerSeen, leaseEvent.OtherServer?.ToString() ?? "");
                    _ = Task.Run(() => StopCoreAsync(run));
                }
                else Raise(LeaseChanged, leaseEvent);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Tell(NoticeCodes.PacketFailed, Reason(e));
            }
        }
    }

    /// <summary>엔진이 다루는 DISCOVER와 REQUEST만 알린다.</summary>
    private void ReportRequest(Run run, DhcpMessage message)
    {
        if (message.Op != 1 || !IPAddress.Any.Equals(message.GiAddr) || !message.ClientMac.IsUnicastDevice) return;
        if (message.Type == DhcpMessageType.Discover) Report(run, new(DhcpActivityKind.Discover, message.ClientMac));
        else if (message.Type == DhcpMessageType.Request) Report(run, new(DhcpActivityKind.Request, message.ClientMac));
    }

    private void Report(Run run, DhcpActivity activity)
    {
        if (run.Throttle.Allow(activity)) Raise(Activity, activity);
    }

    private void OnAdaptersChanged()
    {
        Run? run;
        lock (_gate) run = _current;
        if (run is null) return;
        try { run.Changed.Release(); }
        catch (SemaphoreFullException) { /* 이미 신호가 있다 */ }
    }

    /// <summary>어댑터 변화 알림 또는 2초마다 주소와 인터페이스 번호를 확인하고, 수신이 끝나 버리면 중지한다.</summary>
    private async Task SuperviseAsync(Run run)
    {
        var token = run.Monitor.Token;
        try
        {
            while (true)
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var delay = Task.Delay(CheckInterval, deps.Time, wait.Token);
                    var changed = run.Changed.WaitAsync(wait.Token);
                    await Task.WhenAny(delay, changed, run.Pump ?? delay).ConfigureAwait(false);
                    await wait.CancelAsync().ConfigureAwait(false);
                    await Task.WhenAll(delay, changed).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                token.ThrowIfCancellationRequested();
                if (run.Pump is { IsCompleted: true } ended)
                {
                    Fail(ErrorCodes.TransportFailed, ended.Exception is { } e ? Reason(e.InnerException!) : "Receive loop ended");
                    _ = Task.Run(() => StopCoreAsync(run));
                    return;
                }
                if (run.Halted) return;
                await ReconcileAsync(run, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.TransportFailed, Reason(e));
            _ = Task.Run(() => StopCoreAsync(run));
        }
    }

    private async Task ReconcileAsync(Run run, CancellationToken token)
    {
        var adapter = FindAdapter(run);
        if (adapter is not { IsUp: true })
        {
            // 장비가 재부팅하면 링크가 끊긴다. 중지하지 않고 기다린다
            if (!run.LinkDown)
            {
                run.Throttle.Reset();
                Tell(NoticeCodes.LinkDown, run.Adapter.Name);
            }
            run.LinkDown = true;
            return;
        }
        if (run.LinkDown) Tell(NoticeCodes.LinkUp, adapter.Name);
        run.LinkDown = false;

        var server = run.Request.Config.ServerAddress;
        if (adapter.HasAddress(server)) run.AddressLost = false;
        else if (!run.Owned)
        {
            if (!run.AddressLost) Tell(NoticeCodes.AddressMissing, server.ToString());
            run.AddressLost = true;
        }
        else
        {
            try
            {
                await deps.Addresses.ApplyAsync(adapter, server, run.Request.Config.PrefixLength, token).ConfigureAwait(false);
                Tell(NoticeCodes.AddressReapplied, server.ToString());
                run.AddressLost = false;
            }
            catch (AddressAlreadyPresentException)
            {
                run.AddressLost = false; // 앞서 우리가 넣은 것이 남아 있다
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (!run.AddressLost) Tell(NoticeCodes.AddressReapplyFailed, Reason(e));
                run.AddressLost = true;
                return;
            }
        }

        if (adapter.Index == run.Index && run.Transport is not null) return;
        await CloseTransportAsync(run).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try
        {
            OpenTransport(run, adapter);
            StartPump(run);
            run.TransportLost = false;
            Tell(NoticeCodes.TransportRecreated, adapter.Index.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e)
        {
            await CloseTransportAsync(run).ConfigureAwait(false);
            if (!run.TransportLost) Tell(NoticeCodes.TransportRecreateFailed, Reason(e));
            run.TransportLost = true;
        }
    }

    private static async Task CloseTransportAsync(Run run)
    {
        var (cancel, pump, transport, probe) = (run.PumpCancel, run.Pump, run.Transport, run.Probe);
        (run.PumpCancel, run.Pump, run.Transport, run.Probe) = (null, null, null, null);
        if (cancel is not null) await cancel.CancelAsync().ConfigureAwait(false);
        if (pump is not null) await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancel?.Dispose();
        try
        {
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot close the DHCP sockets: {0}", e.Message);
        }
        try
        {
            probe?.Dispose();
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot close the ARP probe: {0}", e.Message);
        }
    }

    /// <summary>거꾸로 되돌리고 끝낸다. _operation을 쥔 채 부른다.</summary>
    private async Task EndAsync(Run run, bool faulted)
    {
        if (run.Running || run.Saved is not null || run.FirewallOpened) SetState(SessionState.Stopping);
        deps.Adapters.Changed -= OnAdaptersChanged;
        await run.Monitor.CancelAsync().ConfigureAwait(false);
        if (run.Supervisor is not null) await run.Supervisor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await CloseTransportAsync(run).ConfigureAwait(false);

        if (run.FirewallOpened) faulted |= !await CloseFirewallAsync().ConfigureAwait(false);
        if (run.Saved is { } saved) faulted |= !await UndoAsync(saved).ConfigureAwait(false);
        run.Lock?.Dispose();
        lock (_gate)
        {
            _current = null;
            run.Start.Dispose();
        }
        SetState(faulted ? SessionState.Faulted : SessionState.Stopped);
        run.Ended.TrySetResult();
    }

    private async Task<bool> CloseFirewallAsync()
    {
        try
        {
            await deps.Firewall.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.FirewallCloseFailed, Reason(e));
            return false;
        }
    }

    private async Task<bool> UndoAsync(SavedAddress saved)
    {
        try
        {
            await deps.Addresses.RestoreAsync(saved, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.RestoreFailed, Reason(e)); // 복원 파일은 남긴다
            return false;
        }
        try
        {
            deps.Restore.Delete();
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.RestoreFileDeleteFailed, Reason(e));
            return false;
        }
    }

    public async Task StopAsync(CancellationToken cancel = default)
    {
        Run? run;
        lock (_gate)
        {
            run = _current;
            // 잠금 안에서 취소의 뒤 작업이 돌지 않게 한다
            _ = run?.Start.CancelAsync();
        }
        if (run is null) return;
        await StopCoreAsync(run).WaitAsync(cancel).ConfigureAwait(false);
        // 시작 중이었으면 그쪽이 되돌린다
        await run.Ended.Task.WaitAsync(cancel).ConfigureAwait(false);
    }

    /// <summary>동작 중인 그 실행만 끝낸다. 그 사이에 새로 시작한 것은 건드리지 않는다.</summary>
    private async Task StopCoreAsync(Run only)
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            bool current;
            lock (_gate) current = _current == only;
            if (current && only.Running) await EndAsync(only, faulted: false).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
    }

    public Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default)
    {
        string? invalid = null;
        lock (_gate)
        {
            if (_current is { } run)
            {
                var copy = new Dictionary<MacAddress, IPAddress>(reservations);
                invalid = DhcpConfigRules.Validate(run.Request.Config with { Reservations = copy });
                if (invalid is null)
                {
                    run.Reservations = copy;
                    run.Engine?.SetReservations(copy);
                }
            }
        }
        if (invalid is null) return Task.FromResult(true);
        Fail(ErrorCodes.ConfigInvalid, invalid);
        return Task.FromResult(false);
    }

    public async Task<bool> RestoreAsync(CancellationToken cancel = default)
    {
        bool busy;
        lock (_gate)
        {
            if (_disposed) return false;
            busy = _current is not null;
        }
        if (busy)
        {
            Fail(ErrorCodes.AlreadyRunning);
            return false;
        }
        await _operation.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            lock (_gate)
                if (_current is not null) busy = true;
            if (busy)
            {
                Fail(ErrorCodes.AlreadyRunning);
                return false;
            }
            using var held = deps.Restore.TryLock();
            if (held is null)
            {
                Fail(ErrorCodes.AnotherInstance);
                return false;
            }
            var clean = true;
            try
            {
                if (!deps.Restore.Exists) Tell(NoticeCodes.NothingToRestore);
                else Tell(NoticeCodes.Restored, await RestoreSavedAsync().ConfigureAwait(false));
            }
            catch (Failure e)
            {
                Raise(Error, e.Error);
                clean = false;
            }
            clean &= await CloseFirewallAsync().ConfigureAwait(false);
            SetState(clean ? SessionState.Stopped : SessionState.Faulted);
            return clean;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Fail(ErrorCodes.RestoreFailed, Reason(e));
            return false;
        }
        finally
        {
            _operation.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
        // 복원 명령이 돌고 있으면 끝날 때까지 기다린다
        await _operation.WaitAsync().ConfigureAwait(false);
        _operation.Release();
        deps.Adapters.Dispose();
    }

    private void SetState(SessionState state)
    {
        if (_state == state) return;
        _state = state;
        Raise(StateChanged, state);
    }

    private void Tell(string code, params string[] args) => Raise(Notice, new SessionNotice(code, args));

    private void Fail(string code, params string[] args) => Raise(Error, new SessionError(code, args));

    /// <summary>구독자의 예외가 되돌리기나 수신을 끊지 않게 한다.</summary>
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

    private static string Flag(bool value) => value ? "true" : "false";

    /// <summary>OS의 오류 문구는 언어에 따라 달라 코드만 낸다.</summary>
    private static string Reason(Exception e) => e switch
    {
        SocketException s => $"socket error {s.SocketErrorCode}",
        _ => Ascii($"{e.GetType().Name}: {e.Message}"),
    };

    private static string Ascii(string text)
    {
        var clean = new string(text.Take(300).Select(c => c is >= ' ' and <= '~' ? c : c is '\n' or '\r' ? ' ' : '?').ToArray());
        return clean.Trim();
    }
}
