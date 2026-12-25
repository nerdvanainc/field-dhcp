using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>각 단계의 호출 순서를 남기고, 지정한 단계에서 실패하거나 멈춘다.</summary>
internal sealed class Steps
{
    private readonly List<string> _log = [], _byAdapter = [];
    public int CountFor(string step, string adapterId) { lock (_log) return _byAdapter.Count(s => s == $"{step}:{adapterId}"); }
    public Dictionary<string, Exception> Fail { get; } = [];
    public string? HangAt { get; set; }
    public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>"단계" 또는 "단계:어댑터" 에서 시험이 풀어 줄 때까지 멈춘다.</summary>
    public Dictionary<string, TaskCompletionSource> Gates { get; } = [];

    public IReadOnlyList<string> Log { get { lock (_log) return _log.ToArray(); } }
    public int Count(string step) => Log.Count(s => s == step);

    public void Do(string step)
    {
        lock (_log) _log.Add(step);
        if (Fail.TryGetValue(step, out var e)) throw e;
    }

    public async Task DoAsync(string step, CancellationToken cancel, string? adapterId = null)
    {
        Do(step);
        if (adapterId is not null)
        {
            lock (_log) _byAdapter.Add($"{step}:{adapterId}");
            if (Fail.TryGetValue($"{step}:{adapterId}", out var e)) throw e;
            if (Gates.TryGetValue($"{step}:{adapterId}", out var own)) await own.Task.WaitAsync(cancel);
        }
        if (Gates.TryGetValue(step, out var gate)) await gate.Task.WaitAsync(cancel);
        if (HangAt != step) return;
        Hanging.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancel);
    }
}

internal sealed class FakeAdapters : IAdapterProvider
{
    private readonly Lock _gate = new();
    private List<AdapterInfo> _list = [Sample.Adapter()];
    public bool Disposed { get; private set; }
    public event Action? Changed;
    public IReadOnlyList<AdapterInfo> GetAdapters() { lock (_gate) return _list.ToArray(); }
    public void Set(params AdapterInfo[] list) { lock (_gate) _list = [.. list]; }
    public void Update(string id, Func<AdapterInfo, AdapterInfo> change) { lock (_gate) _list = [.. _list.Select(a => a.Id == id ? change(a) : a)]; }
    public void Replace(AdapterInfo one) { lock (_gate) _list = [.. _list.Select(a => a.Id == one.Id ? one : a)]; }
    public void RaiseChanged() => Changed?.Invoke();
    public void Dispose() => Disposed = true;
}

internal sealed class FakeAddresses(Steps steps, FakeAdapters adapters) : IAddressConfigurator
{
    public SavedAddress? Restored;

    public async Task<SavedAddress> CaptureAsync(AdapterInfo a, CancellationToken c)
    {
        await steps.DoAsync("capture", c, a.Id);
        return new SavedAddress(a.Id, a.Name, Method, [], PreviousConnection);
    }

    public AddressMethod Method { get; set; } = AddressMethod.WindowsTemporary;
    public string? PreviousConnection { get; set; }
    private readonly HashSet<(string Id, IPAddress Address)> _temps = [];
    /// <summary>지금 PC에 남아 있는 임시 주소.</summary>
    public IReadOnlyList<(string Id, IPAddress Address)> Temps { get { lock (_temps) return [.. _temps]; } }
    /// <summary>추가를 시도한 주소.</summary>
    public List<(string Id, IPAddress Address, int Prefix)> Added { get; } = [];
    public List<IPAddress> Removed { get; } = [];
    /// <summary>주소별로 추가에서 낼 예외.</summary>
    public Dictionary<string, Exception> FailAdd { get; } = [];
    /// <summary>추가하기 직전에 부른다. 그때의 복원 파일을 확인한다.</summary>
    public Action<IPAddress>? OnAdd { get; set; }
    /// <summary>지운 직후에 부른다.</summary>
    public Action<IPAddress>? OnRemove { get; set; }

    private void Reflect(string id, IPAddress address, bool present)
        => adapters.Update(id, a => a with
        {
            Addresses = present ? [.. a.Addresses, address] : [.. a.Addresses.Where(x => !x.Equals(address))],
        });

    /// <summary>밖에서 주소가 사라진 것처럼 한다.</summary>
    public void Lose(string id, IPAddress address) { lock (_temps) _temps.Remove((id, address)); Reflect(id, address, false); }

    public async Task ApplyAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c)
    {
        await steps.DoAsync("apply", c, a.Id);
        adapters.Replace(a with { Address = address, PrefixLength = prefix, Origin = AddressOrigin.Static });
    }

    public async Task RestoreAsync(SavedAddress saved, CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        Restored = saved;
        await steps.DoAsync("restore", c, saved.AdapterId);
        foreach (var added in saved.Addresses)
        {
            bool mine;
            lock (_temps) mine = _temps.Remove((saved.AdapterId, added.Address));
            if (mine) Reflect(saved.AdapterId, added.Address, false);
        }
    }

    public async Task AddTemporaryAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c)
    {
        OnAdd?.Invoke(address);
        lock (Added) Added.Add((a.Id, address, prefix));
        await steps.DoAsync("add-temp", c, a.Id);
        if (FailAdd.TryGetValue(address.ToString(), out var e)) throw e;
        lock (_temps) _temps.Add((a.Id, address));
        Reflect(a.Id, address, true);
    }

    public async Task RemoveTemporaryAsync(AdapterInfo a, IPAddress address, CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        lock (Removed) Removed.Add(address);
        await steps.DoAsync("remove-temp", c, a.Id);
        lock (_temps) _temps.Remove((a.Id, address));
        Reflect(a.Id, address, false);
        OnRemove?.Invoke(address);
    }
}

internal sealed class FakeTimeService(Steps steps) : ITimeService
{
    public bool Running { get; set; } = true;
    /// <summary>멈춤 요청은 갔지만 제때 끝나지 않는다.</summary>
    public bool StopsButTimesOut { get; set; }

    public async Task<bool> IsActiveAsync(CancellationToken c)
    {
        await steps.DoAsync("time-query", c);
        return Running;
    }

    public async Task StopAsync(CancellationToken c)
    {
        await steps.DoAsync("time-stop", c);
        Running = false;
        if (StopsButTimesOut) throw new TimeoutException("stop pending");
    }

    public async Task StartAsync(CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        await steps.DoAsync("time-start", c);
        Running = true;
    }
}

internal sealed class FakeNtp(Steps steps) : INtpTransport
{
    private readonly Channel<NtpDatagram> _incoming = Channel.CreateUnbounded<NtpDatagram>();
    public bool Disposed { get; private set; }
    public List<(byte[] Data, IPEndPoint To)> Sent { get; } = [];
    public int FailSends { get; set; }
    public void Deliver(byte[] data, IPEndPoint from) => _incoming.Writer.TryWrite(new(data, from));
    public void Break() => _incoming.Writer.TryComplete(new SocketException((int)SocketError.NetworkDown));

    public IAsyncEnumerable<NtpDatagram> ReceiveAsync(CancellationToken c)
    {
        steps.Do("ntp-ready");
        return _incoming.Reader.ReadAllAsync(c);
    }

    public Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c)
    {
        if (FailSends > 0) { FailSends--; throw new SocketException((int)SocketError.HostUnreachable); }
        lock (Sent) Sent.Add((data, to));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        steps.Do("ntp-dispose");
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeTftp(Steps steps) : ITftpListener
{
    private readonly Channel<TftpDatagram> _incoming = Channel.CreateUnbounded<TftpDatagram>();
    public bool Disposed { get; private set; }
    public void Deliver(byte[] data, IPEndPoint from) => _incoming.Writer.TryWrite(new(data, from));
    public void Break() => _incoming.Writer.TryComplete(new SocketException((int)SocketError.NetworkDown));
    public IAsyncEnumerable<TftpDatagram> ReceiveAsync(CancellationToken c) => _incoming.Reader.ReadAllAsync(c);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        steps.Do("tftp-dispose");
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeFirewall(Steps steps) : IFirewall
{
    public bool AddsRules { get; set; } = true;
    public string? TftpGuidance { get; set; }
    public Dictionary<string, (IPAddress Server, int Prefix)> TftpScope { get; } = [];

    public async Task<string?> OpenTftpServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c)
    {
        lock (TftpScope) TftpScope[a.Id] = (serverAddress, prefix);
        await steps.DoAsync("open-tftp", c, a.Id);
        return TftpGuidance;
    }

    public async Task CloseTftpServerAsync(string adapterId, CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        await steps.DoAsync("close-tftp", c, adapterId);
    }

    public string? Guidance { get; set; }
    public string? TimeGuidance { get; set; }
    public Dictionary<string, (IPAddress Server, int Prefix)> TimeScope { get; } = [];

    public async Task<string?> OpenTimeServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c)
    {
        lock (TimeScope) TimeScope[a.Id] = (serverAddress, prefix);
        await steps.DoAsync("open-time", c, a.Id);
        return TimeGuidance;
    }

    public async Task CloseTimeServerAsync(string adapterId, CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        await steps.DoAsync("close-time", c, adapterId);
    }

    public async Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c)
    {
        await steps.DoAsync("open", c, a.Id);
        return Guidance;
    }

    public async Task CloseAsync(string adapterId, CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        await steps.DoAsync("close", c, adapterId);
    }

    /// <summary>남은 규칙 정리. 단계 기록에는 넣지 않는다.</summary>
    public List<string[]> Cleaned { get; } = [];

    public Task CleanAsync(IReadOnlyList<string> adapterIds, CancellationToken c)
    {
        lock (Cleaned) Cleaned.Add([.. adapterIds]);
        return steps.Fail.TryGetValue("clean", out var e) ? Task.FromException(e) : Task.CompletedTask;
    }
}

internal sealed class FakeDetector(Steps steps) : IOtherServerDetector
{
    public OtherServerResult Result { get; set; } = new(OtherServerStatus.NotFound, null, null);

    /// <summary>검사에 쓴 xid.</summary>
    public Dictionary<string, uint> Xids { get; } = [];
    /// <summary>DISCOVER가 나간 것처럼 시험이 끼어들 곳.</summary>
    public Action<AdapterInfo, uint>? OnSend { get; set; }

    public async Task<OtherServerResult> FindAsync(AdapterInfo a, uint xid, CancellationToken c)
    {
        lock (Xids) Xids[a.Id] = xid;
        OnSend?.Invoke(a, xid);
        await steps.DoAsync("detect", c, a.Id);
        return Result;
    }
}

internal sealed class FakeStore(Steps steps) : IRestoreStore
{
    private readonly List<SavedAddress> _entries = [];
    public IReadOnlyList<SavedAddress> Entries { get { lock (_entries) return _entries.ToArray(); } }
    /// <summary>항목이 하나뿐인 시험에서 쓴다. 넣으면 그 항목 하나만 남는다.</summary>
    public SavedAddress? Saved
    {
        get { lock (_entries) return _entries.Count == 0 ? null : _entries[^1]; }
        set { lock (_entries) { _entries.Clear(); if (value is not null) _entries.Add(value); } }
    }
    public void Seed(params SavedAddress[] list) { lock (_entries) { _entries.Clear(); _entries.AddRange(list); } }
    public List<SavedAddress> History { get; } = [];
    public bool Locked { get; private set; }
    public bool LockTaken { get; set; }
    public int Locks;
    public string FilePath => "restore.json";
    public bool Exists => Entries.Count > 0 || TimeServiceStopped || FirewallAdapters.Count > 0;
    private readonly List<string> _firewall = [];
    public IReadOnlyList<string> FirewallAdapters { get { lock (_firewall) return _firewall.ToArray(); } }
    public void SetFirewallAdapter(string adapterId, bool opened)
    {
        steps.Do(opened ? "fw-record" : "fw-forget");
        lock (_firewall)
        {
            _firewall.Remove(adapterId);
            if (opened) _firewall.Add(adapterId);
        }
    }
    public bool TimeServiceStopped { get; set; }
    public void SetTimeServiceStopped(bool stopped) { steps.Do("save-time"); TimeServiceStopped = stopped; }
    public IReadOnlyList<SavedAddress> Load() { steps.Do("load"); return Entries; }

    public void Save(SavedAddress saved)
    {
        steps.Do("save");
        lock (_entries)
        {
            _entries.RemoveAll(e => e.AdapterId == saved.AdapterId);
            _entries.Add(saved);
            History.Add(saved);
        }
    }

    public void Delete(string adapterId) { steps.Do("delete"); lock (_entries) _entries.RemoveAll(e => e.AdapterId == adapterId); }

    public IDisposable? TryLock()
    {
        if (LockTaken || Locked) return null;
        Locked = true;
        Locks++;
        return new Release(this);
    }

    private sealed class Release(FakeStore store) : IDisposable
    {
        public void Dispose() => store.Locked = false;
    }
}

internal sealed class FakeTransport(Steps steps, int index) : IDhcpTransport
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
    public int Index => index;
    public bool Disposed { get; private set; }
    public List<(byte[] Data, IPEndPoint To)> Sent { get; } = [];
    public int FailSends { get; set; }

    public event Action<uint>? RequestSeen;
    /// <summary>수신 소켓이 BOOTP 요청을 본 것처럼 알린다.</summary>
    public void See(uint xid) => RequestSeen?.Invoke(xid);
    public void Deliver(byte[] data) => _incoming.Writer.TryWrite(data);
    public void Break() => _incoming.Writer.TryComplete(new SocketException((int)SocketError.NetworkDown));

    public IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c) => _incoming.Reader.ReadAllAsync(c);

    public Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c)
    {
        if (FailSends > 0) { FailSends--; throw new SocketException((int)SocketError.HostUnreachable); }
        lock (Sent) Sent.Add((data, to));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        steps.Do("transport-dispose");
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeProbe : IArpProbe
{
    public bool Disposed { get; private set; }
    public Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel) => Task.FromResult<MacAddress?>(null);
    public void Dispose() => Disposed = true;
}

internal sealed class FakeListener : IArpListener
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
    public bool Disposed { get; private set; }
    public void Deliver(byte[] frame) => _incoming.Writer.TryWrite(frame);
    public void Break() => _incoming.Writer.TryComplete(new IOException("capture stopped"));
    public IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c) => _incoming.Reader.ReadAllAsync(c);
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
}

/// <summary>훑기에 답하는 장비들.</summary>
internal sealed class FakeNetwork
{
    public Dictionary<string, MacAddress> Hosts { get; } = [];
    public List<(IPAddress Source, IPAddress Target)> Probed { get; } = [];
    /// <summary>true면 답하지 않고 취소될 때까지 기다린다.</summary>
    public bool Hang { get; set; }
    public Exception? Fail { get; set; }
    public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>있으면 시험이 풀 때까지 답을 미룬다.</summary>
    public TaskCompletionSource? Gate { get; set; }
    /// <summary>이 주소만 답하지 않고 취소될 때까지 기다린다.</summary>
    public HashSet<string> Silent { get; } = [];
    /// <summary>다른 장비가 이미 쓰는 주소.</summary>
    public HashSet<string> InUse { get; } = [];
    /// <summary>추가한 뒤의 확인에서야 드러나는 주소.</summary>
    public HashSet<string> InUseAfterAdd { get; } = [];
    private readonly HashSet<string> _asked = [];
    public bool Check(string address)
    {
        lock (_asked) return InUse.Contains(address) || (!_asked.Add(address) && InUseAfterAdd.Contains(address));
    }
    public int Count { get { lock (Probed) return Probed.Count; } }

    internal sealed class Probe(FakeNetwork network, IPAddress source) : IArpProbe
    {
        public async Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel)
        {
            lock (network.Probed) network.Probed.Add((source, address));
            if (network.Fail is { } e) throw e;
            if (network.Gate is { } gate) await gate.Task.WaitAsync(cancel);
            if (network.Silent.Contains(address.ToString())) await Task.Delay(Timeout.Infinite, cancel);
            if (network.Hang)
            {
                network.Hanging.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancel);
            }
            return network.Hosts.TryGetValue(address.ToString(), out var mac) ? mac : null;
        }

        public void Dispose() { }
    }
}

internal sealed class FakeOwner : IPortOwner
{
    public string? Describe(int udpPort) => "other.exe (PID 42)";
}

/// <summary>가짜 의존을 묶고 이벤트를 모은다.</summary>
internal sealed class Rig : IAsyncDisposable
{
    public static readonly MacAddress Device = new(0x020000000099);

    public Steps Steps { get; } = new();
    public FakeAdapters Adapters { get; } = new();
    public FakeAddresses Addresses { get; }
    public FakeFirewall Firewall { get; }
    public FakeDetector Detector { get; }
    public FakeStore Store { get; }
    public FakeTimeService TimeService { get; }
    public Dictionary<string, FakeNtp> Ntp { get; } = [];
    public Dictionary<string, FakeTftp> Tftp { get; } = [];
    private readonly List<(string Id, TftpDatagram Request)> _requests = [];
    public IReadOnlyList<(string Id, TftpDatagram Request)> TftpRequests { get { lock (_requests) return _requests.ToArray(); } }
    /// <summary>123번이 아직 놓이지 않은 것처럼 이 횟수만큼 여는 데 실패한다.</summary>
    public int NtpBusy { get; set; }
    private readonly List<(string Id, IPAddress Address)> _served = [];
    public IReadOnlyList<(string Id, IPAddress Address)> TimeServed { get { lock (_served) return _served.ToArray(); } }
    public FakeTimeProvider Time { get; } = new();
    public List<FakeTransport> Transports { get; } = [];
    public List<FakeProbe> Probes { get; } = [];
    public ServerManager Session { get; }

    private readonly List<SessionState> _states = [];
    private readonly List<LeaseEvent> _leases = [];
    private readonly List<SessionNotice> _notices = [];
    private readonly List<SessionError> _errors = [];
    private readonly List<DhcpActivity> _activity = [];
    /// <summary>어댑터 ID와 함께 남긴 이벤트.</summary>
    public List<(string? Id, object Event)> Tagged { get; } = [];
    public T[] Of<T>(string? id) { lock (Tagged) return Tagged.Where(t => t.Id == id).Select(t => t.Event).OfType<T>().ToArray(); }
    private void Tag(string? id, object e) { lock (Tagged) Tagged.Add((id, e)); }
    public Dictionary<string, FakeTransport> Latest { get; } = [];
    public Dictionary<string, FakeListener> Listeners { get; } = [];
    public int ListenersOpened;
    public Exception? ListenFails { get; set; }
    public FakeNetwork Network { get; } = new();
    public List<PcSubnet> PcSubnets { get; } = [];
    public bool PcSubnetsFail { get; set; }
    private readonly List<(string Id, StaticDevice Device)> _found = [];
    public IReadOnlyList<(string Id, StaticDevice Device)> Found { get { lock (_found) return _found.ToArray(); } }
    private readonly List<FindProgress> _progress = [];
    public IReadOnlyList<FindProgress> Progress { get { lock (_progress) return _progress.ToArray(); } }

    public Rig()
    {
        Addresses = new(Steps, Adapters);
        Firewall = new(Steps);
        Detector = new(Steps);
        Store = new(Steps);
        TimeService = new(Steps);
        Session = new ServerManager(Dependencies());
        Watch(Session);
    }

    public SessionDependencies Dependencies(IRestoreStore? store = null) => new(
        Adapters, Addresses, Firewall, Detector, new FakeOwner(), store ?? Store,
        (a, _) =>
        {
            Steps.Do("transport");
            var t = new FakeTransport(Steps, a.Index);
            lock (Transports) { Transports.Add(t); Latest[a.Id] = t; }
            return t;
        },
        (_, _) => { var p = new FakeProbe(); lock (Probes) Probes.Add(p); return p; },
        Time, TimeService,
        (a, _) =>
        {
            Steps.Do("ntp");
            if (NtpBusy > 0) { NtpBusy--; throw new SocketException((int)SocketError.AddressAlreadyInUse); }
            var t = new FakeNtp(Steps);
            lock (Transports) Ntp[a.Id] = t;
            return t;
        },
        a =>
        {
            if (ListenFails is { } e) throw e;
            var listener = new FakeListener();
            lock (Transports) Listeners[a.Id] = listener;
            Interlocked.Increment(ref ListenersOpened);
            return listener;
        },
        (_, source) => new FakeNetwork.Probe(Network, source),
        (_, address, _) => Task.FromResult(Network.Check(address.ToString())))
    {
        PcSubnets = () => PcSubnetsFail ? throw new System.Net.NetworkInformation.NetworkInformationException() : [.. PcSubnets],
        CreateTftpListener = (a, _) =>
        {
            Steps.Do("tftp");
            var t = new FakeTftp(Steps);
            lock (Transports) Tftp[a.Id] = t;
            return t;
        },
    };

    public void Watch(IServerControl control)
    {
        control.StateChanged += (id, s) => { Tag(id, s); lock (_states) _states.Add(s); };
        control.LeaseChanged += (id, e) => { Tag(id, e); lock (_leases) _leases.Add(e); };
        control.Notice += (id, n) => { Tag(id, n); lock (_notices) _notices.Add(n); };
        control.Error += (id, e) => { Tag(id, e); lock (_errors) _errors.Add(e); };
        control.Activity += (id, a) => { Tag(id, a); lock (_activity) _activity.Add(a); };
        control.TimeServed += (id, a) => { lock (_served) _served.Add((id, a)); };
        control.StaticDeviceFound += (id, d) => { lock (_found) _found.Add((id, d)); };
        control.FindProgressChanged += (id, p) => { lock (_progress) _progress.Add(p); };
        control.TftpRequested += (id, r) => { lock (_requests) _requests.Add((id, r)); };
    }

    public IReadOnlyList<SessionState> States { get { lock (_states) return _states.ToArray(); } }
    public IReadOnlyList<LeaseEvent> Leases { get { lock (_leases) return _leases.ToArray(); } }
    public IReadOnlyList<string> Notices { get { lock (_notices) return _notices.Select(n => n.Code).ToArray(); } }
    public IReadOnlyList<SessionNotice> NoticeList { get { lock (_notices) return _notices.ToArray(); } }
    public IReadOnlyList<string> Errors { get { lock (_errors) return _errors.Select(n => n.Code).ToArray(); } }
    public IReadOnlyList<SessionError> ErrorList { get { lock (_errors) return _errors.ToArray(); } }
    public FakeTransport Transport => Transports[^1];
    public IReadOnlyList<DhcpActivity> Activity { get { lock (_activity) return _activity.ToArray(); } }

    public static SessionRequest Request(bool unverified = false, bool connected = false, string server = "192.168.100.1", int prefix = 24)
        => new(Sample.WinId, DhcpConfigRules.CreateDefault(IPAddress.Parse(server), prefix), [], unverified, connected);

    public static byte[] Packet(DhcpMessageType type, IPAddress? serverId = null, IPAddress? requested = null, uint xid = 1)
    {
        var m = new DhcpMessage { Op = 1, Xid = xid, ClientMac = Device, Type = type };
        if (serverId is not null) m.Options[54] = serverId.GetAddressBytes();
        if (requested is not null) m.Options[50] = requested.GetAddressBytes();
        return m.ToBytes();
    }

    /// <summary>다른 스레드의 결과를 기다린다. 가짜 시계의 주기 확인이 필요하면 advance를 준다.</summary>
    public async Task Until(Func<bool> condition, TimeSpan? advance = null)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (condition()) return;
            if (advance is { } step) Time.Advance(step);
            await Task.Delay(5);
        }
        Assert.Fail($"Condition not met. Steps: {string.Join(' ', Steps.Log)}; notices: {string.Join(' ', Notices)}; errors: {string.Join(' ', Errors)}");
    }

    public ValueTask DisposeAsync() => Session.DisposeAsync();
}
