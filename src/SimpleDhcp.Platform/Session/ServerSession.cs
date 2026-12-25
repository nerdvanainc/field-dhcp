using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Diagnostics;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Ntp;

namespace SimpleDhcp.Platform;

/// <summary>서버(ServerManager와 ServerSession)가 쓰는 것 전부. 시험에서는 가짜를 넣는다.</summary>
public sealed record SessionDependencies(
    IAdapterProvider Adapters, IAddressConfigurator Addresses, IFirewall Firewall, IOtherServerDetector OtherServers,
    IPortOwner PortOwner, IRestoreStore Restore,
    Func<AdapterInfo, IPAddress, IDhcpTransport> CreateTransport,
    Func<AdapterInfo, IPAddress, IArpProbe> CreateArpProbe,
    TimeProvider Time, ITimeService TimeService,
    Func<AdapterInfo, IPAddress, INtpTransport> CreateTimeTransport,
    Func<AdapterInfo, IArpListener> CreateArpListener,
    Func<AdapterInfo, IPAddress, IArpProbe> CreateSweepProbe,
    Func<AdapterInfo, IPAddress, CancellationToken, Task<bool>> IsAddressInUse)
{
    /// <summary>어댑터 목록에 없는 것(VPN 등)까지 포함한 PC의 모든 대역.</summary>
    public Func<IReadOnlyList<PcSubnet>> PcSubnets { get; init; } = () => [];
    /// <summary>어댑터 목록에 없는 것까지 포함한 PC의 MAC.</summary>
    public Func<IEnumerable<MacAddress>> PcMacs { get; init; } = () => [];
    /// <summary>69번 수신을 여는 방법. 없으면 TFTP를 켤 수 없다.</summary>
    public Func<AdapterInfo, IPAddress, ITftpListener>? CreateTftpListener { get; init; }
}

/// <summary>
/// 어댑터 하나의 서버. 한 번 시작해서 끝나면 버린다.
/// 검사 → 저장 → IP 적용 → 방화벽 → 수신 → 시간 서버의 순서와 되돌리기를 맡는다.
/// 시간 서버의 실패는 시간 서버만 끄고 DHCP는 계속한다.
/// 되돌리기는 취소하지 않으며, 한 단계가 실패해도 나머지를 계속한다.
/// 여러 어댑터에 걸친 일(잠금, 남은 복원, 시작 차례, 대역 겹침)은 <see cref="ServerManager"/>가 맡는다.
/// </summary>
internal sealed partial class ServerSession
{
    private const int ServerPort = 67, TimePort = 123;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private const int TimeOpenAttempts = 5;
    private static readonly TimeSpan TimeOpenRetry = TimeSpan.FromMilliseconds(100);

    private readonly ServerManager host;
    private readonly SessionDependencies deps;
    private readonly Run _run;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _operation = new(1, 1);
    private bool _ended; // _gate
    private SessionState _state = SessionState.Stopped;

    public ServerSession(ServerManager host, SessionDependencies deps, SessionRequest request, CancellationToken cancel)
    {
        this.host = host;
        this.deps = deps;
        _run = new Run(request, CancellationTokenSource.CreateLinkedTokenSource(cancel), deps.Time);
        CancelToken = _run.Start.Token;
    }

    /// <summary>시작부터 되돌리기가 끝날 때까지의 상태.</summary>
    private sealed partial class Run(SessionRequest request, CancellationTokenSource start, TimeProvider time)
    {
        public ActivityThrottle Throttle { get; } = new(time);
        public SessionRequest Request { get; } = request;
        public CancellationTokenSource Start { get; } = start;
        public IReadOnlyDictionary<MacAddress, IPAddress> Reservations = InSubnet(request.Config, request.Config.Reservations); // _gate
        public DhcpEngine? Engine;

        public AdapterInfo Adapter = null!;
        public bool UseExisting;
        /// <summary>프로그램이 주소를 넣었는지. 넣은 주소만 다시 넣고 되돌린다.</summary>
        public bool Owned;
        public SavedAddress? Saved;
        public bool FirewallOpened;
        /// <summary>복원 파일에 이 어댑터의 방화벽 기록이 있다.</summary>
        public bool FirewallRecorded;
        /// <summary>앞서 남은 기록을 정리하지 못했다. 이번에 연 것만 닫아서는 뺄 수 없다.</summary>
        public bool FirewallLeftover;
        public bool Running;
        /// <summary>고정 IP 장비 찾기. Running이 될 때 만든다.</summary>
        public StaticWork? Static;

        /// <summary>같은 망 검사. 시작이 끝날 때까지 지켜본다.</summary>
        public NetworkProbes.Watch? Watch;

        public int Index;
        public IDhcpTransport? Transport;
        public IArpProbe? Probe;
        public CancellationTokenSource? PumpCancel;
        public Task? Pump;
        public volatile bool Halted;

        // 시간 서버
        /// <summary>켜라고 했고 아직 포기하지 않았다.</summary>
        public bool TimeWanted;
        /// <summary>횟수 제한을 기억하므로 소켓을 다시 열어도 같은 것을 쓴다.</summary>
        public NtpService? Time;
        public INtpTransport? TimeTransport;
        public CancellationTokenSource? TimeCancel;
        public Task? TimePump;
        public int TimeIndex;
        /// <summary>소켓을 다시 열어야 한다.</summary>
        public bool TimeStale;
        public bool TimeFirewallOpened;

        public CancellationTokenSource Monitor { get; } = new();
        public SemaphoreSlim Changed { get; } = new(0, 1);
        public Task? Supervisor;
        public bool LinkDown, AddressLost, TransportLost;
        /// <summary>되돌리기까지 끝났다.</summary>
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public string AdapterId => _run.Request.AdapterId;
    /// <summary>예약은 이 어댑터의 대역에 드는 것만 남긴 설정.</summary>
    public DhcpServerConfig Config => _run.Request.Config with { Reservations = _run.Reservations };
    public CancellationToken CancelToken { get; }

    /// <summary>훑기와 [연결]로 쓰는 임시 대역. 관리자가 잠금 안에서 쓴다.</summary>
    public List<(IPAddress Address, int Prefix)> TemporarySubnets { get; } = [];

    /// <summary>Running일 때만 있다.</summary>
    public StaticWork? Static => _state == SessionState.Running ? _run.Static : null;

    /// <summary>대역 검사를 통과해 자리를 잡았을 때의 어댑터 이름. 차례를 기다리는 동안은 null. 관리자가 잠금 안에서 쓴다.</summary>
    public string? ClaimedName { get; set; }

    /// <param name="prepare">검사 전에 관리자가 하는 일(차례 기다림, 잠금, 남은 복원, 대역 겹침).</param>
    public async Task<bool> StartAsync(Func<CancellationToken, Task> prepare)
    {
        var run = _run;
        var token = CancelToken;
        // 여기까지는 곧바로 중지를 부를 수 있게 동기로 하고, 나머지는 호출자를 막지 않는다
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Yield();
            SetState(SessionState.Checking);
            await prepare(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            run.Watch = host.Probes.Begin(AdapterId);
            await CheckAsync(run, token).ConfigureAwait(false);
            SetState(SessionState.Starting);
            await ApplyAsync(run, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 늦게 도착한 검사 요청
            CheckSameNetwork(run);

            run.Running = true;
            run.Static = new StaticWork(host, deps, this, run.Adapter, run.Saved, run.Owned,
                () => run.Engine?.Leases ?? []);
            SetState(SessionState.Running);
            run.Static.StartListener(FindAdapter(run) ?? run.Adapter);
            StartPump(run);
            StartTimePump(run);
            StartTftpPump(run);
            deps.Adapters.Changed += OnAdaptersChanged;
            run.Supervisor = Task.Run(() => SuperviseAsync(run));
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await EndAsync(run, faulted: false).ConfigureAwait(false);
            return false;
        }
        catch (StartFailure e)
        {
            host.Raise(AdapterId, e.Error);
            await EndAsync(run, e.Faulted).ConfigureAwait(false);
            return false;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.StartFailed, ErrorText.Reason(e));
            await EndAsync(run, faulted: false).ConfigureAwait(false);
            return false;
        }
        finally
        {
            run.Watch?.Dispose();
            _operation.Release();
        }
    }

    private static void CheckSameNetwork(Run run)
    {
        if (run.Watch?.SeenOn is { } other) throw new StartFailure(ErrorCodes.SameNetwork, other);
    }

    private async Task CheckAsync(Run run, CancellationToken token)
    {
        var request = run.Request;
        var config = Config;
        var adapter = deps.Adapters.GetAdapters().FirstOrDefault(a => a.Id == request.AdapterId)
            ?? throw new StartFailure(ErrorCodes.AdapterNotFound, request.AdapterId);
        run.Adapter = adapter;
        if (DhcpConfigRules.Validate(config) is { } invalid) throw new StartFailure(ErrorCodes.ConfigInvalid, invalid);

        var server = config.ServerAddress;
        run.UseExisting = adapter.HasAddress(server);
        var primaryStatic = adapter.Origin == AddressOrigin.Static && adapter.Address is not null;
        if (primaryStatic && (!run.UseExisting || (server.Equals(adapter.Address) && adapter.PrefixLength != config.PrefixLength)))
            throw new StartFailure(ErrorCodes.StaticAddressMismatch, adapter.Address!.ToString(),
                adapter.PrefixLength.ToString(CultureInfo.InvariantCulture));

        var dhcp = adapter.Origin == AddressOrigin.Dhcp;
        if ((dhcp || adapter.HasGateway) && !request.AllowConnectedNetwork)
            throw new StartFailure(ErrorCodes.ConnectedNetwork, Flag(dhcp), Flag(adapter.HasGateway));

        // 검사 규칙부터 적는다
        if (deps.Firewall.AddsRules) RecordFirewall(run);

        OtherServerResult found;
        try
        {
            found = await deps.OtherServers.FindAsync(adapter, run.Watch!.Xid, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            found = new(OtherServerStatus.Unknown, null, ErrorText.Reason(e));
        }
        token.ThrowIfCancellationRequested();
        CheckSameNetwork(run);
        if (found.Status == OtherServerStatus.Found)
            throw new StartFailure(ErrorCodes.OtherServer, found.Server?.ToString() ?? "");
        if (found.Status == OtherServerStatus.Unknown)
        {
            var reason = ErrorText.Ascii(found.Reason ?? "");
            if (!request.AllowUnverified) throw new StartFailure(ErrorCodes.Unverified, reason);
            Tell(NoticeCodes.Unverified, reason);
        }
    }

    /// <summary>적지 못하면 규칙을 추가하지 않는다.</summary>
    private void RecordFirewall(Run run)
    {
        try
        {
            run.FirewallLeftover = deps.Restore.FirewallAdapters.Contains(AdapterId);
            if (!run.FirewallLeftover) deps.Restore.SetFirewallAdapter(AdapterId, true);
            run.FirewallRecorded = true;
        }
        catch (Exception e)
        {
            throw new StartFailure(ErrorCodes.SaveFailed, ErrorText.Reason(e));
        }
    }

    private bool ForgetFirewall()
    {
        try
        {
            deps.Restore.SetFirewallAdapter(AdapterId, false);
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.RestoreFileDeleteFailed, ErrorText.Reason(e));
            return false;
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
        string? guidance;
        try
        {
            guidance = await deps.Firewall.OpenAsync(run.Adapter, server, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            throw new StartFailure(ErrorCodes.FirewallFailed, ErrorText.Reason(e));
        }
        token.ThrowIfCancellationRequested();

        var adapter = FindAdapter(run) ?? run.Adapter;
        try
        {
            OpenTransport(run, adapter);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new StartFailure(ErrorCodes.PortInUse, ServerPort.ToString(CultureInfo.InvariantCulture),
                DescribeOwner(ServerPort));
        }
        catch (Exception e)
        {
            throw new StartFailure(ErrorCodes.TransportFailed, ErrorText.Reason(e));
        }

        lock (_gate)
            // 옵션 42는 123번을 실제로 연 뒤에 켠다
            // 부팅 정보는 69번을 실제로 연 뒤에 켠다
            run.Engine = new DhcpEngine(
                run.Request.Config with { Reservations = run.Reservations, TimeServer = false, BootFile = null },
                run.Request.KnownLeases,
                (address, c) => run.Probe?.ProbeAsync(address, c) ?? Task.FromResult<MacAddress?>(null), deps.Time);

        // Linux의 방화벽 안내는 하나로 모아 낸다
        if (run.Request.Config.TimeServer && await StartTimeServerAsync(run, adapter, token).ConfigureAwait(false) is { } time)
            guidance = guidance is null ? time : $"{guidance}\n{time}";
        if (run.Request.Config.Tftp && await StartTftpServerAsync(run, adapter, token).ConfigureAwait(false) is { } tftp)
            guidance = guidance is null ? tftp : $"{guidance}\n{tftp}";
        if (guidance is not null) Tell(NoticeCodes.FirewallManual, guidance);
    }

    /// <summary>
    /// 시간 서비스 중지 → 방화벽 → 123번. 어느 단계가 실패해도 시간 서버만 끄고 돌아온다.
    /// 반환값은 시간 서버의 방화벽 안내다.
    /// </summary>
    private async Task<string?> StartTimeServerAsync(Run run, AdapterInfo adapter, CancellationToken token)
    {
        var server = run.Request.Config.ServerAddress;
        var prefix = run.Request.Config.PrefixLength;
        try
        {
            await host.TimeHold.AcquireAsync(this, token).ConfigureAwait(false);
        }
        // 서비스 조작은 취소하지 않으므로 그 실패는 중지하는 중에도 시작 실패가 아니다
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Fail(ErrorCodes.TimeServiceStopFailed, ErrorText.Reason(e));
            token.ThrowIfCancellationRequested();
            return null;
        }
        token.ThrowIfCancellationRequested();
        run.TimeWanted = true;

        run.TimeFirewallOpened = true;
        string? guidance;
        try
        {
            guidance = await deps.Firewall.OpenTimeServerAsync(run.Adapter, server, prefix, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Fail(ErrorCodes.TimeFirewallFailed, ErrorText.Reason(e));
            await DropTimeServerAsync(run).ConfigureAwait(false);
            return null;
        }
        token.ThrowIfCancellationRequested();

        run.Time = new NtpService(server, prefix, deps.Time);
        await OpenTimeTransportAsync(run, adapter, TimeOpenAttempts).ConfigureAwait(false);
        return run.TimeWanted ? guidance : null;
    }

    /// <summary>열면 옵션 42를 켠다. 주소를 아직 쓸 수 없으면 다음 확인 때 다시 하고, 그 밖의 실패는 포기한다.</summary>
    /// <param name="attempts">처음에는 방금 멈춘 서비스가 포트를 늦게 놓을 수 있어 몇 번 더 해 본다.</param>
    private async Task OpenTimeTransportAsync(Run run, AdapterInfo adapter, int attempts)
    {
        try
        {
            for (var left = attempts; ; left--)
            {
                try
                {
                    run.TimeTransport = deps.CreateTimeTransport(adapter, run.Request.Config.ServerAddress);
                    break;
                }
                catch (SocketException e) when (left > 1
                    && e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                {
                    await Task.Delay(TimeOpenRetry).ConfigureAwait(false);
                }
            }
            run.TimeIndex = adapter.Index;
            run.TimeStale = false;
            run.Engine!.SetTimeServer(true);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            run.TimeStale = true;
            run.Engine!.SetTimeServer(false);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            Fail(ErrorCodes.TimePortInUse, DescribeOwner(TimePort));
            await DropTimeServerAsync(run).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.TimeServerFailed, ErrorText.Reason(e));
            await DropTimeServerAsync(run).ConfigureAwait(false);
        }
    }

    /// <summary>시간 서버만 끈다. 멈춰 둔 서비스는 다른 어댑터가 쓰지 않으면 바로 다시 시작한다.</summary>
    private async Task DropTimeServerAsync(Run run)
    {
        run.TimeWanted = false;
        run.Engine?.SetTimeServer(false);
        await CloseTimeTransportAsync(run).ConfigureAwait(false);
        if (run.TimeFirewallOpened && await CloseTimeFirewallAsync().ConfigureAwait(false)) run.TimeFirewallOpened = false;
        await host.TimeHold.ReleaseAsync(this).ConfigureAwait(false);
    }

    private async Task<bool> CloseTimeFirewallAsync()
    {
        try
        {
            await deps.Firewall.CloseTimeServerAsync(AdapterId, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.FirewallCloseFailed, ErrorText.Reason(e));
            return false;
        }
    }

    private void StartTimePump(Run run)
    {
        if (run.TimeTransport is not { } transport) return;
        var cancel = new CancellationTokenSource();
        run.TimeCancel = cancel;
        run.TimePump = Task.Run(() => TimePumpAsync(run, transport, cancel.Token));
    }

    private async Task TimePumpAsync(Run run, INtpTransport transport, CancellationToken token)
    {
        await foreach (var request in transport.ReceiveAsync(token).ConfigureAwait(false))
        {
            var received = deps.Time.GetUtcNow();
            if (run.Halted || request.From.Port == 0) continue;
            try
            {
                if (run.Time!.Handle(request.Data, request.From.Address, received) is not { } reply) continue;
                await transport.SendAsync(reply, request.From, token).ConfigureAwait(false);
                if (run.Time.ShouldReport(request.From.Address)) host.Raise(AdapterId, request.From.Address);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // 장비가 다시 묻는다. 화면에 알릴 일은 아니다
                System.Diagnostics.Trace.TraceWarning("Cannot answer a time request: {0}", e.Message);
            }
        }
    }

    /// <summary>소켓이 고장 났거나 주소, 링크, 인터페이스 번호가 바뀌었으면 다시 연다.</summary>
    private async Task ReconcileTimeAsync(Run run, AdapterInfo adapter, CancellationToken token)
    {
        if (!run.TimeWanted) return;
        if (run.TimePump is { IsCompleted: true }) run.TimeStale = true;
        if (!run.TimeStale && run.TimeIndex == adapter.Index) return;
        await CloseTimeTransportAsync(run).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await OpenTimeTransportAsync(run, adapter, attempts: 1).ConfigureAwait(false);
        StartTimePump(run);
    }

    private static async Task CloseTimeTransportAsync(Run run)
    {
        var (cancel, pump, transport) = (run.TimeCancel, run.TimePump, run.TimeTransport);
        (run.TimeCancel, run.TimePump, run.TimeTransport) = (null, null, null);
        if (cancel is not null) await cancel.CancelAsync().ConfigureAwait(false);
        if (pump is not null) await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancel?.Dispose();
        try
        {
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot close the time server socket: {0}", e.Message);
        }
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
            throw new StartFailure(ErrorCodes.AddressFailed, ErrorText.Reason(e));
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
            throw new StartFailure(ErrorCodes.AddressConflict, server.ToString());
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            if (FindAdapter(run) is { IsUp: false } down) throw new StartFailure(ErrorCodes.NoLink, down.Name);
            throw new StartFailure(ErrorCodes.AddressFailed, ErrorText.Reason(e));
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
            try { deps.Restore.Delete(saved.AdapterId); }
            catch (Exception x) { System.Diagnostics.Trace.TraceWarning("Cannot delete the restore file: {0}", x.Message); }
            throw new StartFailure(ErrorCodes.SaveFailed, ErrorText.Reason(e));
        }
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

    private string DescribeOwner(int port)
    {
        try { return deps.PortOwner.Describe(port) ?? ""; }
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
        run.Transport.RequestSeen += xid => host.Probes.Seen(xid, AdapterId, adapter.Name);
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
                        Tell(NoticeCodes.SendFailed, ErrorText.Reason(e));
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
                    host.Raise(AdapterId, leaseEvent);
                    Fail(ErrorCodes.OtherServerSeen, leaseEvent.OtherServer?.ToString() ?? "");
                    _ = Task.Run(() => StopCoreAsync(run));
                }
                else host.Raise(AdapterId, leaseEvent);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Tell(NoticeCodes.PacketFailed, ErrorText.Reason(e));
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
        if (run.Throttle.Allow(activity)) host.Raise(AdapterId, activity);
    }

    private void OnAdaptersChanged()
    {
        try { _run.Changed.Release(); }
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
                    Fail(ErrorCodes.TransportFailed, ended.Exception is { } e ? ErrorText.Reason(e.InnerException!) : "Receive loop ended");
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
            Fail(ErrorCodes.TransportFailed, ErrorText.Reason(e));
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
            run.TimeStale = true;
            run.Static?.LinkLost();
            run.TftpStale = true;
            return;
        }
        if (run.LinkDown) Tell(NoticeCodes.LinkUp, adapter.Name);
        run.LinkDown = false;

        var server = run.Request.Config.ServerAddress;
        if (adapter.HasAddress(server))
        {
            if (run.AddressLost) run.TimeStale = run.TftpStale = true;
            run.AddressLost = false;
        }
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
                run.TimeStale = run.TftpStale = true;
            }
            catch (AddressAlreadyPresentException)
            {
                run.AddressLost = false; // 앞서 우리가 넣은 것이 남아 있다
                run.TimeStale = run.TftpStale = true;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (!run.AddressLost) Tell(NoticeCodes.AddressReapplyFailed, ErrorText.Reason(e));
                run.AddressLost = true;
                return;
            }
        }

        await ReconcileTimeAsync(run, adapter, token).ConfigureAwait(false);
        if (run.Static is { } work) await work.ReconcileAsync(adapter, token).ConfigureAwait(false);
        await ReconcileTftpAsync(run, adapter, token).ConfigureAwait(false);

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
            if (!run.TransportLost) Tell(NoticeCodes.TransportRecreateFailed, ErrorText.Reason(e));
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
        // 임시 IP를 쓰는 일이 모두 그친 뒤에 되돌린다
        if (run.Static is { } work)
        {
            await work.CloseAsync().ConfigureAwait(false);
            run.Saved = work.Entry;
        }
        await CloseTransportAsync(run).ConfigureAwait(false);
        await CloseTimeTransportAsync(run).ConfigureAwait(false);
        await CloseTftpListenerAsync(run).ConfigureAwait(false);

        var closed = true;
        if (run.TftpFirewallOpened) closed &= await CloseTftpFirewallAsync().ConfigureAwait(false);
        if (run.TimeFirewallOpened) closed &= await CloseTimeFirewallAsync().ConfigureAwait(false);
        // 검사 규칙만 열었어도 지운 것을 확인한다
        if (run.FirewallOpened || run.FirewallRecorded) closed &= await CloseFirewallAsync().ConfigureAwait(false);
        faulted |= !closed;
        if (run.FirewallRecorded && !run.FirewallLeftover && closed) faulted |= !ForgetFirewall();
        if (run.Saved is { } saved) faulted |= !await UndoAsync(saved).ConfigureAwait(false);
        // 123번을 놓은 뒤에 시간 서비스를 다시 시작한다
        faulted |= !await host.TimeHold.ReleaseAsync(this).ConfigureAwait(false);
        lock (_gate)
        {
            _ended = true;
            run.Start.Dispose();
        }
        // 마지막 상태를 받은 쪽이 곧바로 다시 시작할 수 있게 자리를 먼저 비운다
        host.Ending(this);
        SetState(faulted ? SessionState.Faulted : SessionState.Stopped);
        run.Ended.TrySetResult();
    }

    private async Task<bool> CloseFirewallAsync()
    {
        try
        {
            await deps.Firewall.CloseAsync(AdapterId, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.FirewallCloseFailed, ErrorText.Reason(e));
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
            Fail(ErrorCodes.RestoreFailed, ErrorText.Reason(e)); // 복원 항목은 남긴다
            return false;
        }
        try
        {
            deps.Restore.Delete(saved.AdapterId);
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.RestoreFileDeleteFailed, ErrorText.Reason(e));
            return false;
        }
    }

    /// <summary>시작 중이면 취소를 건다. 되돌리기는 시작 쪽이나 <see cref="StopAsync"/>가 한다.</summary>
    public void Cancel()
    {
        lock (_gate)
            // 잠금 안에서 취소의 뒤 작업이 돌지 않게 한다
            if (!_ended) _ = _run.Start.CancelAsync();
        _run.Static?.Cancel();
    }

    public async Task StopAsync()
    {
        Cancel();
        await StopCoreAsync(_run).ConfigureAwait(false);
        // 시작 중이었으면 그쪽이 되돌린다
        await _run.Ended.Task.ConfigureAwait(false);
    }

    private async Task StopCoreAsync(Run run)
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            bool ended;
            lock (_gate) ended = _ended;
            if (!ended && run.Running) await EndAsync(run, faulted: false).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
    }

    /// <summary>이 어댑터의 대역에 드는 예약만 적용한다. 쓸 수 없는 것이 있으면 오류를 내고 false.</summary>
    public bool SetReservations(IReadOnlyDictionary<MacAddress, IPAddress> reservations)
    {
        string? invalid;
        lock (_gate)
        {
            var copy = InSubnet(Config, reservations);
            invalid = DhcpConfigRules.Validate(Config with { Reservations = copy });
            if (invalid is null)
            {
                _run.Reservations = copy;
                _run.Engine?.SetReservations(copy);
            }
        }
        if (invalid is null) return true;
        Fail(ErrorCodes.ConfigInvalid, invalid);
        return false;
    }

    /// <summary>접두사나 주소가 잘못된 설정은 거르지 않고 설정 검사가 거부하게 둔다.</summary>
    private static Dictionary<MacAddress, IPAddress> InSubnet(DhcpServerConfig config, IReadOnlyDictionary<MacAddress, IPAddress> map)
    {
        var usable = config.PrefixLength is >= 0 and <= 32 && config.ServerAddress.AddressFamily == AddressFamily.InterNetwork;
        return map.Where(p => !usable || p.Value.AddressFamily != AddressFamily.InterNetwork
                || Ipv4.SameSubnet(p.Value, config.ServerAddress, config.PrefixLength))
            .ToDictionary(p => p.Key, p => p.Value);
    }

    private void SetState(SessionState state)
    {
        if (_state == state) return;
        _state = state;
        host.Report(this, state);
    }

    private void Tell(string code, params string[] args) => host.Raise(AdapterId, new SessionNotice(code, args));

    private void Fail(string code, params string[] args) => host.Raise(AdapterId, new SessionError(code, args));

    private static string Flag(bool value) => value ? "true" : "false";
}

/// <summary>시작을 오류 코드와 함께 끝내는 예외.</summary>
internal sealed class StartFailure(string code, params string[] args) : Exception(code)
{
    public SessionError Error { get; } = new(code, args);
    /// <summary>PC에 설정이 남았을 수 있다.</summary>
    public bool Faulted { get; init; }
}

internal static class ErrorText
{
    /// <summary>OS의 오류 문구는 언어에 따라 달라 코드만 낸다.</summary>
    public static string Reason(Exception e) => e switch
    {
        SocketException s => $"socket error {s.SocketErrorCode}",
        _ => Ascii($"{e.GetType().Name}: {e.Message}"),
    };

    public static string Ascii(string text)
    {
        var clean = new string(text.Take(300).Select(c => c is >= ' ' and <= '~' ? c : c is '\n' or '\r' ? ' ' : '?').ToArray());
        return clean.Trim();
    }
}
