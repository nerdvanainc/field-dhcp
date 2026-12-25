using System.Net;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Demo;

/// <summary>--demo용 가짜 자료. 주소는 문서용 대역, MAC은 실제 접두사에 지어낸 뒷자리다.</summary>
internal static class DemoData
{
    public sealed record Device(string Mac, string Address, string Host, string Ko, string En);

    public static readonly Device[] Devices =
    [
        new("B8:27:EB:5D:11:E4", "192.0.2.100", "raspberrypi", "빌드 서버", "Build server"),
        new("00:08:DC:31:7A:02", "192.0.2.101", "", "", ""),
        new("7C:DF:A1:4B:20:9C", "192.0.2.102", "motor-ctrl", "모터 제어 보드", "Motor controller"),
    ];

    /// <summary>둘째 어댑터(demo-usb)의 장비.</summary>
    public static readonly Device[] UsbDevices =
    [
        new("00:1B:21:6A:40:10", "198.51.100.100", "plc-line2", "2라인 PLC", "Line 2 PLC"),
        new("DC:A6:32:8E:55:21", "198.51.100.101", "kiosk", "", ""),
    ];

    private static readonly Device Old = new("24:6F:28:90:AB:CD", "192.0.2.110", "esp32-A490CD", "온습도 센서", "Humidity sensor");

    public static AppData Create(DateTimeOffset now, string language)
    {
        var data = new AppData();
        data.Settings.Language = language;
        data.Settings.AdapterId = "demo-eth";
        data.Settings.ServerAddress = "192.0.2.1";
        data.Settings.SelectedAdapters = ["demo-eth", "demo-usb"];
        data.Settings.Upsert(new AdapterSettings { Id = "demo-eth", Address = "192.0.2.1" });
        data.Settings.Upsert(new AdapterSettings { Id = "demo-usb", Address = "198.51.100.1" });
        data.Leases.Add(new LeaseRecord
        {
            Mac = Old.Mac, Address = Old.Address, HostName = Old.Host, GrantedAt = now.AddDays(-1), ExpiresAt = now.AddHours(-23),
        });
        foreach (var d in Devices.Concat(UsbDevices).Append(Old))
        {
            var alias = language == "ko" ? d.Ko : d.En;
            if (alias.Length > 0) data.Aliases[d.Mac] = alias;
        }
        data.Reservations[Devices[2].Mac] = Devices[2].Address;
        return data;
    }
}

/// <summary>권한도 네트워크도 쓰지 않는 서버. 잠시 뒤 가짜 장비에 IP를 준 것처럼 알린다.</summary>
/// <param name="beforeGrant">첫 어댑터의 첫 OFFER와 부여 사이의 기다림. 그동안 연결 진단 안내가 보인다.</param>
internal sealed class DemoControl(TimeProvider time, TimeSpan step, Func<CancellationToken, Task> beforeGrant) : IServerControl
{
    private readonly Dictionary<string, (SessionState State, CancellationTokenSource Run)> _running = [];

    /// <summary>다른 DHCP 서버가 있는 것처럼 시작에 실패할 어댑터. 화면 캡처에 쓴다.</summary>
    public HashSet<string> Failing { get; } = [];
    /// <summary>시간 서비스를 다시 시작하지 못하는 것처럼 알린다. 화면 캡처에 쓴다.</summary>
    public bool FailTimeRestart { get; set; }
    /// <summary>시간 서버를 켠 어댑터. 있는 동안 시간 서비스를 멈춘 것처럼 알린다. _running 잠금</summary>
    private readonly HashSet<string> _time = [];

    public IReadOnlyDictionary<string, SessionState> States
    {
        get { lock (_running) return _running.ToDictionary(p => p.Key, p => p.Value.State); }
    }
    public SessionState GetState(string adapterId)
    {
        lock (_running) return _running.TryGetValue(adapterId, out var one) ? one.State : SessionState.Stopped;
    }
    public event Action<string, SessionState>? StateChanged;
    public event Action<string, LeaseEvent>? LeaseChanged;
    public event Action<string, DhcpActivity>? Activity;
    public event Action<string, IPAddress>? TimeServed;
    /// <summary>데모는 요청을 받지 않는다. 화면 캡처는 전송 목록을 직접 채운다.</summary>
    public event Action<string, TftpDatagram>? TftpRequested { add { } remove { } }
    /// <summary>69번을 다른 프로그램이 쓰는 것처럼 알린다. 화면 캡처에 쓴다.</summary>
    public bool FailTftp { get; set; }
    public event Action<string?, SessionNotice>? Notice;
    public event Action<string?, SessionError>? Error;
    public event Action<string, StaticDevice>? StaticDeviceFound { add { } remove { } }
    public event Action<string, FindProgress>? FindProgressChanged { add { } remove { } }
    public Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
        => Task.FromResult(false);
    public Task CancelFindAsync(string adapterId, CancellationToken cancel = default) => Task.CompletedTask;
    public Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
        => Task.FromResult(false);

    private void Set(string id, SessionState state, CancellationTokenSource run)
    {
        lock (_running) _running[id] = (state, run);
        StateChanged?.Invoke(id, state);
    }

    public async Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default)
    {
        var id = request.AdapterId;
        var run = new CancellationTokenSource();
        try
        {
            Set(id, SessionState.Checking, run);
            await Task.Delay(step, time, run.Token);
            if (Failing.Contains(id))
            {
                Error?.Invoke(id, new SessionError(ErrorCodes.OtherServer, ["198.51.100.254"]));
                await StopAsync(id, cancel);
                return false;
            }
            Set(id, SessionState.Starting, run);
            await Task.Delay(step, time, run.Token);
            if (request.Config.TimeServer)
            {
                bool first;
                lock (_running) first = _time.Add(id) && _time.Count == 1;
                if (first) Notice?.Invoke(null, new SessionNotice(NoticeCodes.TimeServiceStopped, []));
            }
            Set(id, SessionState.Running, run);
            if (request.Config.Tftp && FailTftp)
                Error?.Invoke(id, new SessionError(ErrorCodes.TftpPortInUse, ["tftpd64.exe (PID 1234)"]));
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        _ = GrantAsync(id, request.Config.TimeServer, run.Token);
        return true;
    }

    private async Task GrantAsync(string id, bool timeServer, CancellationToken cancel)
    {
        try
        {
            var usb = id == "demo-usb";
            var devices = usb ? DemoData.UsbDevices : DemoData.Devices;
            await Task.Delay(step, time, cancel);
            MacAddress.TryParse(devices[0].Mac, out var first);
            Activity?.Invoke(id, new(DhcpActivityKind.Discover, first));
            Activity?.Invoke(id, new(DhcpActivityKind.Offer, first));
            if (!usb) await beforeGrant(cancel);
            foreach (var device in devices)
            {
                await Task.Delay(step, time, cancel);
                MacAddress.TryParse(device.Mac, out var mac);
                Activity?.Invoke(id, new(DhcpActivityKind.Request, mac));
                var now = time.GetUtcNow();
                var lease = new Lease(mac, IPAddress.Parse(device.Address), device.Host.Length > 0 ? device.Host : null,
                    now, now.AddHours(1));
                LeaseChanged?.Invoke(id, new LeaseEvent(LeaseEventKind.Granted, lease, null));
                if (timeServer) TimeServed?.Invoke(id, lease.Address);
            }
        }
        catch (OperationCanceledException) { }
    }

    public Task StopAsync(string? adapterId = null, CancellationToken cancel = default)
    {
        List<(string Id, CancellationTokenSource Run)> targets;
        lock (_running)
        {
            targets = _running.Where(p => adapterId is null || p.Key == adapterId).Select(p => (p.Key, p.Value.Run)).ToList();
            foreach (var (id, _) in targets) _running.Remove(id);
        }
        foreach (var (id, run) in targets)
        {
            run.Cancel();
            StateChanged?.Invoke(id, SessionState.Stopped);
        }
        var restart = false;
        lock (_running)
            foreach (var (id, _) in targets) restart |= _time.Remove(id) && _time.Count == 0;
        if (!restart) return Task.CompletedTask;
        if (FailTimeRestart) Error?.Invoke(null, new SessionError(ErrorCodes.TimeServiceStartFailed, ["Access is denied."]));
        else Notice?.Invoke(null, new SessionNotice(NoticeCodes.TimeServiceRestarted, []));
        return Task.CompletedTask;
    }

    public Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default)
        => Task.FromResult(true);

    public Task<bool> RestoreAsync(CancellationToken cancel = default) => Task.FromResult(true);

    public async ValueTask DisposeAsync() => await StopAsync();
}

internal sealed class DemoAdapters : IAdapterProvider
{
    public event Action? Changed { add { } remove { } }

    public IReadOnlyList<AdapterInfo> GetAdapters() =>
    [
        new("demo-eth", "Ethernet", "Demo Ethernet", 1, new MacAddress(0x020000000001), true, true, false, false,
            AddressOrigin.LinkLocal, IPAddress.Parse("169.254.10.20"), 16),
        new("demo-usb", "USB LAN", "Demo USB Ethernet", 3, new MacAddress(0x020000000003), true, true, false, false,
            AddressOrigin.LinkLocal, IPAddress.Parse("169.254.30.40"), 16),
        new("demo-wifi", "Wi-Fi", "Demo Wi-Fi", 2, new MacAddress(0x020000000002), true, false, false, true,
            AddressOrigin.Dhcp, IPAddress.Parse("203.0.113.23"), 24),
        new("demo-virtual", "vEthernet (WSL)", "Demo virtual adapter", 4, new MacAddress(0x020000000004), true, true, true, false,
            AddressOrigin.Static, IPAddress.Parse("172.28.0.1"), 20),
    ];

    public void Dispose() { }
}

internal sealed class DemoRestore : IRestoreStore
{
    public string FilePath => "";
    public bool Exists => false;
    public IReadOnlyList<SavedAddress> Load() => [];
    public void Save(SavedAddress saved) { }
    public void Delete(string adapterId) { }
    public bool TimeServiceStopped => false;
    public void SetTimeServiceStopped(bool stopped) { }
    public IDisposable? TryLock() => null;
}

internal sealed class DemoScan(TimeSpan delay) : IPortScan
{
    public async Task<IReadOnlyList<ServiceInfo>> ScanAsync(IPAddress address, IReadOnlyList<int> ports, int concurrency,
        IProgress<ScanProgress>? progress, Action<ServiceInfo>? found, CancellationToken cancel)
    {
        ServiceInfo[] open = address.GetAddressBytes()[3] switch
        {
            100 => [new(22, ServiceKind.Ssh, true, "SSH-2.0-OpenSSH_9.6"), new(80, ServiceKind.Http, true, "nginx"),
                new(5900, ServiceKind.Vnc, true, "RFB 003.008")],
            101 => [new(80, ServiceKind.Http, true, null), new(502, ServiceKind.Modbus, false, null)],
            102 => [new(23, ServiceKind.Telnet, true, "login:"), new(443, ServiceKind.Https, false, null),
                new(8080, ServiceKind.Http, false, null)],
            _ => [],
        };
        var full = ports.Count > 1000;
        for (var i = 1; i <= 20; i++)
        {
            await Task.Delay(full ? delay * 4 : delay / 20, cancel);
            progress?.Report(new ScanProgress(ports.Count * i / 20, ports.Count));
        }
        var result = open.Where(s => ports.Contains(s.Port)).ToList();
        foreach (var service in result) found?.Invoke(service);
        return result;
    }
}

internal sealed class DemoPinger : IPinger
{
    private int _count;

    public async Task<PingReply> SendAsync(IPAddress address, int timeoutMs, CancellationToken cancel)
    {
        await Task.Delay(20, cancel);
        var n = Interlocked.Increment(ref _count);
        return n % 17 == 0 ? new PingReply(null, "timeout") : new PingReply(1 + n * 7 % 5, null);
    }
}
