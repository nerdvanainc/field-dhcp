using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>각 단계의 호출 순서를 남기고, 지정한 단계에서 실패하거나 멈춘다.</summary>
internal sealed class Steps
{
    private readonly List<string> _log = [];
    public Dictionary<string, Exception> Fail { get; } = [];
    public string? HangAt { get; set; }
    public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> Log { get { lock (_log) return _log.ToArray(); } }
    public int Count(string step) => Log.Count(s => s == step);

    public void Do(string step)
    {
        lock (_log) _log.Add(step);
        if (Fail.TryGetValue(step, out var e)) throw e;
    }

    public async Task DoAsync(string step, CancellationToken cancel)
    {
        Do(step);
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
    public void RaiseChanged() => Changed?.Invoke();
    public void Dispose() => Disposed = true;
}

internal sealed class FakeAddresses(Steps steps, FakeAdapters adapters) : IAddressConfigurator
{
    public SavedAddress? Restored;

    public async Task<SavedAddress> CaptureAsync(AdapterInfo a, CancellationToken c)
    {
        await steps.DoAsync("capture", c);
        return new SavedAddress(a.Id, a.Name, AddressMethod.WindowsTemporary, [], null);
    }

    public async Task ApplyAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c)
    {
        await steps.DoAsync("apply", c);
        adapters.Set(a with { Address = address, PrefixLength = prefix, Origin = AddressOrigin.Static });
    }

    public async Task RestoreAsync(SavedAddress saved, CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        Restored = saved;
        await steps.DoAsync("restore", c);
    }

    public Task AddTemporaryAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c) => throw new NotSupportedException();
    public Task RemoveTemporaryAsync(AdapterInfo a, IPAddress address, CancellationToken c) => throw new NotSupportedException();
}

internal sealed class FakeFirewall(Steps steps) : IFirewall
{
    public string? Guidance { get; set; }

    public async Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c)
    {
        await steps.DoAsync("open", c);
        return Guidance;
    }

    public async Task CloseAsync(CancellationToken c)
    {
        Assert.False(c.IsCancellationRequested);
        await steps.DoAsync("close", c);
    }
}

internal sealed class FakeDetector(Steps steps) : IOtherServerDetector
{
    public OtherServerResult Result { get; set; } = new(OtherServerStatus.NotFound, null, null);

    public async Task<OtherServerResult> FindAsync(AdapterInfo a, CancellationToken c)
    {
        await steps.DoAsync("detect", c);
        return Result;
    }
}

internal sealed class FakeStore(Steps steps) : IRestoreStore
{
    public SavedAddress? Saved { get; set; }
    public List<SavedAddress> History { get; } = [];
    public bool Locked { get; private set; }
    public bool LockTaken { get; set; }
    public string FilePath => "restore.json";
    public bool Exists => Saved is not null;
    public SavedAddress? Load() { steps.Do("load"); return Saved; }
    public void Save(SavedAddress saved) { steps.Do("save"); Saved = saved; History.Add(saved); }
    public void Delete() { steps.Do("delete"); Saved = null; }

    public IDisposable? TryLock()
    {
        if (LockTaken || Locked) return null;
        Locked = true;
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
    public FakeTimeProvider Time { get; } = new();
    public List<FakeTransport> Transports { get; } = [];
    public List<FakeProbe> Probes { get; } = [];
    public ServerSession Session { get; }

    private readonly List<SessionState> _states = [];
    private readonly List<LeaseEvent> _leases = [];
    private readonly List<SessionNotice> _notices = [];
    private readonly List<SessionError> _errors = [];
    private readonly List<DhcpActivity> _activity = [];

    public Rig()
    {
        Addresses = new(Steps, Adapters);
        Firewall = new(Steps);
        Detector = new(Steps);
        Store = new(Steps);
        Session = new ServerSession(Dependencies());
        Watch(Session);
    }

    public SessionDependencies Dependencies(IRestoreStore? store = null) => new(
        Adapters, Addresses, Firewall, Detector, new FakeOwner(), store ?? Store,
        (a, _) =>
        {
            Steps.Do("transport");
            var t = new FakeTransport(Steps, a.Index);
            lock (Transports) Transports.Add(t);
            return t;
        },
        (_, _) => { var p = new FakeProbe(); lock (Probes) Probes.Add(p); return p; },
        Time);

    public void Watch(IServerControl control)
    {
        control.StateChanged += s => { lock (_states) _states.Add(s); };
        control.LeaseChanged += e => { lock (_leases) _leases.Add(e); };
        control.Notice += n => { lock (_notices) _notices.Add(n); };
        control.Error += e => { lock (_errors) _errors.Add(e); };
        control.Activity += a => { lock (_activity) _activity.Add(a); };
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
