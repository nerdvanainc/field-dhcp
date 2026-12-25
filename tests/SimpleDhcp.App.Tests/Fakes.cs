using System.Globalization;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Vendors;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Tests;

internal sealed class FakeControl : IServerControl
{
    private readonly Dictionary<string, SessionState> _states = [];

    /// <summary>마지막으로 시작을 요청한 어댑터. 어댑터를 지정하지 않은 사건은 이 어댑터의 것이다.</summary>
    public string AdapterId = "eth";
    public SessionState State => GetState(AdapterId);
    public IReadOnlyDictionary<string, SessionState> States
    {
        get { lock (_states) return new Dictionary<string, SessionState>(_states); }
    }
    public SessionState GetState(string adapterId)
    {
        lock (_states) return _states.GetValueOrDefault(adapterId);
    }
    public event Action<string, SessionState>? StateChanged;
    public event Action<string, LeaseEvent>? LeaseChanged;
    public event Action<string?, SessionNotice>? Notice;
    public event Action<string?, SessionError>? Error;
    public event Action<string, DhcpActivity>? Activity;
    public event Action<string, IPAddress>? TimeServed;
    public void Serve(string id, string ip) => TimeServed?.Invoke(id, IPAddress.Parse(ip));
    public event Action<string, StaticDevice>? StaticDeviceFound { add { } remove { } }
    public event Action<string, FindProgress>? FindProgressChanged { add { } remove { } }
    public Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
        => Task.FromResult(false);
    public Task CancelFindAsync(string adapterId, CancellationToken cancel = default) => Task.CompletedTask;
    public Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
        => Task.FromResult(false);
    public event Action<string, TftpDatagram>? TftpRequested;
    public void Ask(string id, IPEndPoint from, byte[] data) => TftpRequested?.Invoke(id, new TftpDatagram(data, from));

    public void Seen(DhcpActivityKind kind, MacAddress mac) => SeenOn(AdapterId, kind, mac);
    public void SeenOn(string id, DhcpActivityKind kind, MacAddress mac) => Activity?.Invoke(id, new DhcpActivity(kind, mac));

    public readonly List<SessionRequest> Starts = [];
    public readonly List<IReadOnlyDictionary<MacAddress, IPAddress>> Reservations = [];
    public int Stops, Restores, Disposes;
    /// <summary>시작 요청마다 차례로 쓰는 동작. 없으면 성공한다.</summary>
    public readonly Queue<Func<SessionRequest, Task<bool>>> OnStart = new();
    public Func<Task> OnDispose = () => Task.CompletedTask;
    public bool RestoreResult = true;

    public void Set(SessionState state) => Set(AdapterId, state);

    public void Set(string id, SessionState state)
    {
        lock (_states)
        {
            if (state == SessionState.Stopped) _states.Remove(id);
            else _states[id] = state;
        }
        StateChanged?.Invoke(id, state);
    }

    public void Lease(LeaseEventKind kind, Lease? lease) => LeaseOn(AdapterId, kind, lease);
    public void LeaseOn(string id, LeaseEventKind kind, Lease? lease) => LeaseChanged?.Invoke(id, new LeaseEvent(kind, lease, null));
    public void Tell(string code, params string[] args) => TellOn(AdapterId, code, args);
    public void TellOn(string? id, string code, params string[] args) => Notice?.Invoke(id, new SessionNotice(code, args));
    public void Fail(string code, params string[] args) => FailOn(AdapterId, code, args);
    public void FailOn(string? id, string code, params string[] args) => Error?.Invoke(id, new SessionError(code, args));

    /// <summary>오류 하나를 내고 실패하는 시작.</summary>
    public void Reject(string code, params string[] args) => OnStart.Enqueue(request =>
    {
        FailOn(request.AdapterId, code, args);
        Set(request.AdapterId, SessionState.Stopped);
        return Task.FromResult(false);
    });

    /// <summary>그대로 성공하는 시작. 뒤에 다른 동작을 넣을 때 자리를 채운다.</summary>
    public void Accept() => OnStart.Enqueue(request =>
    {
        Set(request.AdapterId, SessionState.Running);
        return Task.FromResult(true);
    });

    public async Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default)
    {
        Starts.Add(request);
        AdapterId = request.AdapterId;
        Set(request.AdapterId, SessionState.Checking);
        if (OnStart.Count > 0) return await OnStart.Dequeue()(request);
        Set(request.AdapterId, SessionState.Running);
        return true;
    }

    public Task StopAsync(string? adapterId = null, CancellationToken cancel = default)
    {
        Stops++;
        foreach (var id in States.Keys.Where(id => adapterId is null || id == adapterId)) Set(id, SessionState.Stopped);
        return Task.CompletedTask;
    }

    public Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default)
    {
        Reservations.Add(reservations);
        return Task.FromResult(true);
    }

    public Task<bool> RestoreAsync(CancellationToken cancel = default)
    {
        Restores++;
        return Task.FromResult(RestoreResult);
    }

    public async ValueTask DisposeAsync()
    {
        Disposes++;
        await OnDispose();
    }
}

internal sealed class FakeAdapters : IAdapterProvider
{
    public List<AdapterInfo> List = [Make("eth", "Ethernet")];
    public event Action? Changed;
    public IReadOnlyList<AdapterInfo> GetAdapters() => List.ToList();
    public void Raise() => Changed?.Invoke();
    public void Dispose() { }

    public static AdapterInfo Make(string id, string name, bool wired = true, bool virt = false, bool up = true,
        AddressOrigin origin = AddressOrigin.LinkLocal, string? address = "169.254.1.5", int prefix = 16, bool gateway = false)
        => new(id, name, name, 1, new MacAddress(0x020000000001), up, wired, virt, gateway, origin,
            address is null ? null : IPAddress.Parse(address), prefix);
}

internal sealed class FakeRestore : IRestoreStore
{
    public string FilePath => "restore.json";
    public bool Exists { get; set; }
    public Exception? LoadError;
    public int Deletes;
    public IReadOnlyList<SavedAddress> Load()
    {
        if (LoadError is not null) throw LoadError;
        return Exists && HasEntry ? [new SavedAddress("eth", "Ethernet", AddressMethod.WindowsTemporary, [], null)] : [];
    }
    public void Save(SavedAddress saved) { }
    public void Delete(string adapterId) => Deletes++;
    /// <summary>파일에 어댑터 항목이 있다.</summary>
    public bool HasEntry = true;
    public bool TimeServiceStopped { get; set; }
    public void SetTimeServiceStopped(bool stopped) { }
    public IDisposable? TryLock() => null;
}

/// <summary>시험이 결과를 정해 줄 때까지 끝나지 않는 스캐너.</summary>
internal sealed class FakeScan : IPortScan
{
    public sealed class Call(IPAddress address, IReadOnlyList<int> ports, IProgress<ScanProgress>? progress,
        Action<ServiceInfo>? found, CancellationToken cancel)
    {
        public IPAddress Address => address;
        public IReadOnlyList<int> Ports => ports;
        public CancellationToken Cancel => cancel;
        public readonly TaskCompletionSource<IReadOnlyList<ServiceInfo>> Done = new();
        public void Found(ServiceInfo s) => found?.Invoke(s);
        public void Progress(int done, int total) => progress?.Report(new ScanProgress(done, total));
        public void Finish(params ServiceInfo[] result) => Done.TrySetResult(result);
    }

    public readonly List<Call> Calls = [];

    public Task<IReadOnlyList<ServiceInfo>> ScanAsync(IPAddress address, IReadOnlyList<int> ports, int concurrency,
        IProgress<ScanProgress>? progress, Action<ServiceInfo>? found, CancellationToken cancel)
    {
        var call = new Call(address, ports, progress, found, cancel);
        cancel.Register(() => call.Done.TrySetCanceled(cancel));
        lock (Calls) Calls.Add(call);
        return call.Done.Task;
    }
}

internal sealed class FakeSound : INoticeSound
{
    public int Played;
    public void Play() => Played++;
}

internal sealed class FakeTerminal : ITerminal
{
    public readonly List<(ServiceKind Kind, IPAddress Address, int Port, TerminalSettings Settings)> Opened = [];
    public TerminalError Result;

    public TerminalError Open(ServiceKind kind, IPAddress address, int port, TerminalSettings settings)
    {
        Opened.Add((kind, address, port, settings));
        return Result;
    }
}

internal sealed class Harness
{
    public static readonly MacAddress MacA = new(0x7CDFA1000001), MacB = new(0xB827EB000002);
    public static readonly ServiceInfo Ssh = new(22, ServiceKind.Ssh, true, "SSH-2.0"), Http = new(80, ServiceKind.Http, true, null);

    public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero));
    public readonly FakeControl Control = new();
    public readonly FakeAdapters Adapters = new();
    public readonly FakeRestore Restore = new();
    public readonly FakeScan Scan = new();
    public readonly FakeSound Sound = new();
    public bool PausesTimeService = true;
    public readonly AppData Data;
    public readonly MainViewModel Vm;
    public readonly List<DeviceAlert> Alerts = [];
    public readonly List<ConfirmRequest> Confirms = [];
    public readonly Queue<bool> Answers = new();
    public readonly List<string> Copied = [];
    public readonly List<Uri> Opened = [];
    public int Dirty;

    public Harness(AppData? data = null, string language = "en", Action<Harness>? before = null, ITerminal? terminal = null,
        Action<Action>? post = null)
    {
        Data = data ?? new AppData();
        Data.Settings.Language = language;
        before?.Invoke(this);
        Vm = new MainViewModel(Data, new MainDependencies(Control, Adapters, Restore, Scan, VendorDatabase.LoadEmbedded(),
            Time, post ?? (a => a()), Sound, terminal, PausesTimeService), CultureInfo.InvariantCulture);
        Vm.Alert += Alerts.Add;
        Vm.DataChanged += () => Dirty++;
        Vm.Confirm = request =>
        {
            Confirms.Add(request);
            return Task.FromResult(Answers.Count > 0 && Answers.Dequeue());
        };
        Vm.SetClipboard = text => { Copied.Add(text); return Task.CompletedTask; };
        Vm.OpenUri = uri => { Opened.Add(uri); return Task.FromResult(true); };
    }

    public Lease MakeLease(MacAddress mac, string ip, string? host = null, int minutes = 60)
        => new(mac, IPAddress.Parse(ip), host, Time.GetUtcNow(), Time.GetUtcNow().AddMinutes(minutes));

    public void Grant(MacAddress mac, string ip, string? host = null)
        => Control.Lease(LeaseEventKind.Granted, MakeLease(mac, ip, host));

    public async Task StartAsync()
    {
        await Vm.RefreshAdaptersAsync();
        await Vm.StartAsync();
    }

    public void Advance(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));

    public DeviceCardViewModel Card(MacAddress mac) => Vm.Cards.OfType<DeviceCardViewModel>().Single(c => c.Mac == mac);
    public int[] Ports(MacAddress mac) => Card(mac).Services.Select(s => s.Info.Port).ToArray();

    public static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "condition not reached");
    }

    /// <summary>부여 2초 뒤의 자동 확인을 끝낸다.</summary>
    public async Task<FakeScan.Call> ScanAfter(double seconds, params ServiceInfo[] result)
    {
        var count = Scan.Calls.Count;
        Advance(seconds);
        await Until(() => Scan.Calls.Count > count);
        var call = Scan.Calls[^1];
        call.Finish(result);
        await Until(() => Vm.PendingScans == 0);
        return call;
    }
}
