using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Text;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>장비 카드, 서비스 확인, 카드의 동작.</summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan RepeatQuiet = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CopiedFor = TimeSpan.FromSeconds(2);
    private static readonly int[] AllPorts = Enumerable.Range(1, 65535).ToArray();

    private readonly Dictionary<MacAddress, (IPAddress Address, DateTimeOffset At)> _lastGrant = new();
    private ScanSchedule _schedule = null!;
    /// <summary>어댑터별로, 서버가 멈추면 취소하는 것.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _scanCancel = [];
    private IReadOnlyList<int> _autoPorts = KnownPorts.Default;
    private int _concurrency = 64, _pendingScans;
    private ITimer? _copiedTimer;

    public ObservableCollection<CardViewModel> Cards { get; } = [];
    public bool IsEmpty => Cards.Count == 0;
    private IEnumerable<DeviceCardViewModel> Devices => Cards.OfType<DeviceCardViewModel>();
    /// <summary>끝나지 않은 서비스 확인 수.</summary>
    internal int PendingScans => Volatile.Read(ref _pendingScans);

    private void InitializeDevices()
    {
        _schedule = new ScanSchedule(_deps.Time, AutoScanAsync);
        ReadScanSettings();
        foreach (var record in _data.Leases.OrderByDescending(r => r.GrantedAt))
        {
            var lease = record.ToLease();
            var card = NewCard(lease.Mac);
            Update(card, lease);
            Cards.Add(card);
        }
    }

    /// <summary>
    /// 이 장비를 확인할 수 있는 동작 중인 어댑터. 저장 파일에서 불러온 것처럼 어댑터를 모르면 대역으로 찾는다.
    /// </summary>
    private string? ScanOwner(DeviceCardViewModel card)
    {
        // 고정 IP 장비는 들은 어댑터에만 붙어 있어 대역으로 다른 어댑터를 찾지 않는다
        if (card.IsStatic) return StaticOwner(card);
        if (card.AdapterId is { } own && StateOf(own) == SessionState.Running) return own;
        var running = _states.Where(p => p.Value == SessionState.Running).Select(p => p.Key).ToList();
        var bySubnet = card.Address is { } address
            ? running.FirstOrDefault(id => _configs.TryGetValue(id, out var c)
                && Ipv4.SameSubnet(address, c.ServerAddress, c.PrefixLength))
            : null;
        return bySubnet ?? (card.AdapterId is null && running.Count == 1 ? running[0] : null);
    }

    /// <summary>어댑터가 멈출 때 함께 그만둘 장비.</summary>
    private List<DeviceCardViewModel> DevicesOn(string adapterId)
        => Devices.Where(c => c.AdapterId == adapterId || ScanOwner(c) == adapterId).ToList();

    private CancellationToken ScanToken(string adapterId)
    {
        if (!_scanCancel.TryGetValue(adapterId, out var source)) _scanCancel[adapterId] = source = new();
        return source.Token;
    }

    private void RefreshCard(DeviceCardViewModel card)
    {
        card.CanScan = ScanOwner(card) is not null;
        card.AdapterName = ShowNames && card.AdapterId is { } id ? NameOf(id) : "";
        RefreshStatic(card);
        card.Refresh();
    }

    private void ReadScanSettings()
    {
        _autoPorts = _data.Settings.PortList();
        _concurrency = _data.Settings.ScanConcurrency;
    }

    private DeviceCardViewModel? Device(MacAddress mac) => Devices.FirstOrDefault(c => c.Mac == mac);

    private DeviceCardViewModel NewCard(MacAddress mac)
    {
        var card = new DeviceCardViewModel(mac, L)
        {
            Vendor = _deps.Vendors.Find(mac) ?? "",
            IsReserved = _data.Reservations.ContainsKey(mac.ToString()),
            SshUser = () => _data.Settings.SshUser,
        };
        card.Alias = _data.Aliases.GetValueOrDefault(mac.ToString(), "");
        return card;
    }

    private void Update(DeviceCardViewModel card, Lease lease)
    {
        card.Address = lease.Address;
        card.HostName = DeviceText.Clean(lease.HostName, 63);
        card.GrantedAt = lease.GrantedAt;
        card.ExpiresAt = lease.ExpiresAt;
        card.IsOffline = lease.ExpiresAt <= _deps.Time.GetUtcNow();
        card.Refresh();
    }

    private void RefreshCards()
    {
        if (_disposed) return;
        var now = _deps.Time.GetUtcNow();
        foreach (var card in Devices.Where(c => !c.IsStatic))
        {
            var offline = card.ExpiresAt <= now;
            if (offline == card.IsOffline) continue;
            card.IsOffline = offline;
            card.Refresh();
        }
    }

    private void OnLeaseChanged(string adapterId, LeaseEvent e) => _deps.Post(() =>
    {
        if (_disposed) return;
        Diagnose(adapterId, e);
        if (e.Kind == LeaseEventKind.PoolExhausted)
        {
            Add(AppMessage(adapterId, "app.pool-exhausted"));
            RaiseState();
            return;
        }
        if (e.Lease is not { } lease) return;
        var card = Device(lease.Mac);
        // 장비가 다른 어댑터로 옮겨 간 뒤에 옛 어댑터에서 온 것
        // 고정 IP로 찾은 장비의 카드도 늦게 온 반납과 거절로 바꾸지 않는다
        var stale = card is { IsStatic: true } || (card?.AdapterId is { } owner && owner != adapterId);
        switch (e.Kind)
        {
            case LeaseEventKind.Granted:
                Granted(card, lease, adapterId);
                break;
            case LeaseEventKind.Renewed:
                if (card is null)
                {
                    card = NewCard(lease.Mac);
                    Cards.Insert(0, card);
                }
                else if (!lease.Address.Equals(card.Address))
                {
                    _schedule.Cancel(lease.Mac);
                    StartOver(card);
                }
                LeaveStatic(card);
                card.AdapterId = adapterId;
                Update(card, lease);
                RefreshCard(card);
                UpdateLinked();
                Store(lease);
                break;
            case LeaseEventKind.Released:
                if (stale) return;
                Stop(lease.Mac, card);
                if (card is not null) Update(card, lease);
                Store(lease);
                break;
            case LeaseEventKind.Declined:
                Add(AppMessage(adapterId, "app.declined", lease.Address.ToString()));
                RaiseState();
                if (stale) return;
                Stop(lease.Mac, card);
                if (card is null || !lease.Address.Equals(card.Address)) break;
                card.ExpiresAt = lease.ExpiresAt;
                card.IsOffline = true;
                card.Refresh();
                _data.Leases.RemoveAll(r => r.Mac == lease.Mac.ToString());
                Changed();
                break;
        }
        MarkSeen(lease.Mac);
        Raise(nameof(IsEmpty));
    });

    private void OnTimeServed(string adapterId, IPAddress address) => _deps.Post(() =>
    {
        if (_disposed) return;
        // 모르는 장비(고정 IP 등)는 무시한다. 같은 주소의 옛 기록이 있으면 가장 최근에 받은 장비다
        var card = Devices.Where(c => address.Equals(c.Address) && (c.AdapterId ?? ScanOwner(c)) == adapterId)
            .MaxBy(c => c.GrantedAt);
        card?.TimeServed(_deps.Time.GetUtcNow());
    });

    private void Granted(DeviceCardViewModel? card, Lease lease, string adapterId)
    {
        var changed = card?.Address is { } old && !old.Equals(lease.Address);
        if (card is null)
        {
            card = NewCard(lease.Mac);
            Cards.Insert(0, card);
        }
        else
        {
            if (changed) StartOver(card);
            var index = Cards.IndexOf(card);
            if (index > 0) Cards.Move(index, 0);
            LeaveStatic(card);
        }
        card.AdapterId = adapterId;
        Update(card, lease);
        RefreshCard(card);
        UpdateLinked();
        Store(lease);

        // 장비가 연달아 요청해 같은 주소를 다시 받는 일이 있다
        var now = _deps.Time.GetUtcNow();
        var repeated = _lastGrant.TryGetValue(lease.Mac, out var last) && last.Address.Equals(lease.Address)
            && now - last.At < RepeatQuiet;
        _lastGrant[lease.Mac] = (lease.Address, now);
        if (!repeated)
        {
            var name = card.Alias.Length > 0 ? card.Alias : card.HasHostName ? card.HostName : L.NewDevice;
            var detail = card.MacLine + (card.HasHostName ? "\n" + card.HostName : "");
            if (ShowNames) detail = Join(NameOf(adapterId), detail);
            Notify(new DeviceAlert(name, (changed ? L.AlertChanged : L.AlertGranted) + " · " + card.IpText, detail, card.IpText, false));
        }

        card.Scan = ScanState.Waiting;
        card.Refresh();
        _schedule.Start(lease.Mac, lease.Address);
    }

    private void Store(Lease lease)
    {
        var mac = lease.Mac.ToString();
        var record = LeaseRecord.From(lease);
        // 예전 저장 파일의 기록에는 처음 본 시각이 없어 그때의 부여 시각을 쓴다
        record.FirstSeenAt = _data.Leases.FirstOrDefault(r => r.Mac == mac) is { } previous
            ? previous.FirstSeenAt ?? previous.GrantedAt
            : _deps.Time.GetUtcNow();
        _data.Leases.RemoveAll(r => r.Mac == mac);
        _data.Leases.Add(record);
        Changed();
    }

    /// <summary>다른 IP를 받았다. 이전 주소에서 찾은 것은 버린다.</summary>
    private static void StartOver(DeviceCardViewModel card)
    {
        card.CancelWork();
        card.Book.Clear();
        card.Scan = ScanState.None;
        card.SyncServices();
    }

    private void Stop(MacAddress mac, DeviceCardViewModel? card)
    {
        _schedule.Cancel(mac);
        card?.CancelWork();
        if (card is null) return;
        if (card.Scan is ScanState.Waiting or ScanState.Scanning) card.Scan = ScanState.None;
        card.Refresh();
    }

    private void StopScans(string adapterId, IReadOnlyList<DeviceCardViewModel> cards)
    {
        // 먼저 빼 두어야 취소 뒤에 시작하는 작업이 영향을 받지 않는다
        _scanCancel.Remove(adapterId, out var old);
        foreach (var card in cards) Stop(card.Mac, card);
        old?.Cancel();
    }

    private void DisposeDevices()
    {
        _schedule.Dispose();
        foreach (var source in _scanCancel.Values) source.Cancel();
        foreach (var card in Devices) card.CancelWork();
        _copiedTimer?.Dispose();
    }

    // ---- 서비스 확인 ----

    /// <summary>일정에 따라 작업 스레드에서 불린다.</summary>
    private async Task AutoScanAsync(MacAddress mac, IPAddress address, CancellationToken token)
    {
        Interlocked.Increment(ref _pendingScans);
        try
        {
            var ready = new TaskCompletionSource<(DeviceCardViewModel, CancellationToken)?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _deps.Post(() => ready.TrySetResult(Device(mac) is { } found && ScanOwner(found) is { } owner
                ? (found, ScanToken(owner)) : null));
            if (await ready.Task.WaitAsync(token).ConfigureAwait(false) is not var (card, server)) return;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, server, card.Work.Token);
            // 전체 확인이나 다시 확인이 돌고 있으면 끝날 때까지 기다린다
            await card.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                var ports = _autoPorts;
                var cancel = linked.Token;
                // 그사이 중지하면 카드가 "확인 중"에 남으므로 취소된 뒤에는 바꾸지 않는다
                _deps.Post(() => { if (!cancel.IsCancellationRequested) SetScan(card, ScanState.Scanning); });
                var result = await _deps.Scanner.ScanAsync(address, ports, _concurrency, null, null, linked.Token).ConfigureAwait(false);
                if (!cancel.IsCancellationRequested) _deps.Post(() => Apply(card, address, ports, result, user: false));
            }
            finally
            {
                card.Gate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Trace.TraceWarning("Service check failed: {0}", e.Message);
            _deps.Post(() => { if (Device(mac) is { } card) SetScan(card, ScanState.Failed); });
        }
        finally
        {
            Interlocked.Decrement(ref _pendingScans);
        }
    }

    /// <summary>
    /// 고정 IP 장비는 재부팅해도 다시 알려 오지 않으므로, 링크가 끊겨 버린 확인을 다시 붙었을 때 건다.
    /// </summary>
    private void RescanDiscarded(string? adapterId)
    {
        foreach (var card in Devices.Where(c => c.IsStatic && c.AdapterId == adapterId && c.Scan == ScanState.Discarded).ToList())
            ScanIfReachable(card, again: true);
    }

    private static void SetScan(DeviceCardViewModel card, ScanState state)
    {
        card.Scan = state;
        card.Refresh();
    }

    private void Apply(DeviceCardViewModel card, IPAddress address, IReadOnlyList<int> ports,
        IReadOnlyList<ServiceInfo> result, bool user)
    {
        if (_disposed || ScanOwner(card) is not { } owner || !address.Equals(card.Address)) return;
        // 링크가 끊긴 순간의 결과는 "열린 포트 없음"이 된다
        if (_linkDown.Contains(owner))
        {
            SetScan(card, ScanState.Discarded);
            return;
        }
        if (user) card.Book.ApplyUser(ports, result);
        else card.Book.ApplyAuto(ports, result);
        card.ScannedAt = _deps.Time.GetUtcNow();
        card.Scan = ScanState.Done;
        card.SyncServices();
    }

    /// <summary>"서비스 다시 확인". 자동 목록과 지금 보이는 포트를 확인해 결과로 바꾼다.</summary>
    public async Task RecheckAsync(DeviceCardViewModel card)
    {
        if (!card.CanRecheck || card.Address is not { } address || ScanOwner(card) is not { } owner) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ScanToken(owner), card.Work.Token);
        var token = linked.Token;
        Interlocked.Increment(ref _pendingScans);
        card.IsRechecking = true;
        card.Refresh();
        try
        {
            await card.Gate.WaitAsync(token);
            try
            {
                var ports = _autoPorts.Union(card.Book.Services.Select(s => s.Port)).Order().ToList();
                SetScan(card, ScanState.Scanning);
                var result = await Task.Run(() => _deps.Scanner.ScanAsync(address, ports, _concurrency, null, null, token));
                if (!token.IsCancellationRequested) Apply(card, address, ports, result, user: true);
            }
            finally
            {
                card.Gate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Trace.TraceWarning("Service check failed: {0}", e.Message);
            SetScan(card, ScanState.Failed);
        }
        finally
        {
            card.IsRechecking = false;
            card.Refresh();
            Interlocked.Decrement(ref _pendingScans);
        }
    }

    /// <summary>1~65535 전체 확인. 같은 장비의 다른 확인과 동시에 돌지 않는다.</summary>
    public async Task FullScanAsync(DeviceCardViewModel card)
    {
        if (!card.CanStartFullScan || card.Address is not { } address || ScanOwner(card) is not { } owner) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ScanToken(owner), card.Work.Token);
        var token = linked.Token;
        Interlocked.Increment(ref _pendingScans);
        card.FullCancel = linked;
        card.IsFullScanning = true;
        card.FullStarted = false;
        card.FullPercent = 0;
        card.Refresh();
        try
        {
            await card.Gate.WaitAsync(token);
            try
            {
                card.FullStarted = true;
                card.Refresh();
                var progress = new PercentProgress(percent => _deps.Post(() =>
                {
                    if (!card.IsFullScanning) return;
                    card.FullPercent = percent;
                    card.Refresh();
                }));
                var result = await Task.Run(() => _deps.Scanner.ScanAsync(address, AllPorts, _concurrency, progress,
                    found => _deps.Post(() =>
                    {
                        if (token.IsCancellationRequested || !address.Equals(card.Address)) return;
                        card.Book.Add(found);
                        card.SyncServices();
                    }), token));
                if (!token.IsCancellationRequested) Apply(card, address, AllPorts, result, user: true);
            }
            finally
            {
                card.Gate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Trace.TraceWarning("Full scan failed: {0}", e.Message);
            card.Scan = ScanState.Failed;
        }
        finally
        {
            card.FullCancel = null;
            card.IsFullScanning = false;
            card.Refresh();
            Interlocked.Decrement(ref _pendingScans);
        }
    }

    public void CancelFullScan(DeviceCardViewModel card) => card.FullCancel?.Cancel();

    /// <summary>진행률이 1% 바뀔 때만 알린다. 65535번을 그대로 화면에 보내지 않는다.</summary>
    private sealed class PercentProgress(Action<int> report) : IProgress<ScanProgress>
    {
        private int _last = -1;

        public void Report(ScanProgress value)
        {
            var percent = value.Total > 0 ? (int)(value.Done * 100L / value.Total) : 0;
            if (percent == _last) return;
            _last = percent;
            report(percent);
        }
    }

    // ---- 카드의 동작 ----

    public async Task UseServiceAsync(DeviceCardViewModel card, ServiceViewModel service)
    {
        if (card.Address is not { } address) return;
        if (ServiceCommands.Url(address, service.Info) is { } url)
        {
            if (await OpenUriAsync(url)) return;
            var copied = await CopyTextAsync(url.ToString());
            ShowOnCard(card, L.Format(copied ? "about_open_failed" : "open_failed", url));
        }
        else if (ServiceCommands.Command(address, service.Info, _data.Settings.SshUser) is { } command)
            await OpenTerminalAsync(card, address, service.Info, command);
    }

    /// <summary>터미널로 연다. 열 수 없으면 이유를 알리고 명령을 복사한다.</summary>
    private async Task OpenTerminalAsync(DeviceCardViewModel card, IPAddress address, ServiceInfo service, string command)
    {
        if (_deps.Terminal is not { } terminal)
        {
            await CopyCommandAsync(card, command);
            return;
        }
        var s = _data.Settings;
        var error = terminal.Open(service.Kind, address, service.Port,
            new TerminalSettings(s.SshUser, s.TerminalProgram, s.TerminalArguments));
        if (error == TerminalError.None)
        {
            ShowOnCard(card, L.Format("terminal_opened", command));
            return;
        }
        Add(AppMessage(null, TerminalMessageCode(error)));
        RaiseState();
        await CopyCommandAsync(card, command);
    }

    internal static string TerminalMessageCode(TerminalError error) => "app.terminal-" + error switch
    {
        TerminalError.BadUser => "bad-user",
        TerminalError.UserRequired => "user-required",
        TerminalError.BadArguments => "bad-arguments",
        TerminalError.ProgramNotFound => "program-not-found",
        TerminalError.NoSsh => "no-ssh",
        TerminalError.NoTelnet => "no-telnet",
        TerminalError.NoTerminal => "no-terminal",
        TerminalError.LaunchFailed => "launch-failed",
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, "Not a failure"),
    };

    public Task CopyCommandAsync(DeviceCardViewModel card, string command)
        => CopyAsync(card, command, L.Format("copied_value", command));

    /// <summary>기본 브라우저로 연다. 열지 못하면 false.</summary>
    public async Task<bool> OpenUriAsync(Uri uri)
    {
        if (OpenUri is null) return false;
        try { return await OpenUri(uri); }
        catch (Exception e)
        {
            Trace.TraceWarning("Cannot open the browser: {0}", e.Message);
            return false;
        }
    }

    public Task CopyIpAsync(DeviceCardViewModel card) => CopyAsync(card, card.IpText, L.Copied);
    public Task CopyMacAsync(DeviceCardViewModel card) => CopyAsync(card, card.MacText, L.Copied);
    public Task CopyHostAsync(DeviceCardViewModel card) => CopyAsync(card, card.HostName, L.Copied);

    /// <summary>복사하지 못하면 false.</summary>
    public async Task<bool> CopyTextAsync(string text)
    {
        if (SetClipboard is null || text.Length == 0) return false;
        try
        {
            await SetClipboard(text);
            return true;
        }
        catch (Exception e)
        {
            Trace.TraceWarning("Cannot copy: {0}", e.Message);
            return false;
        }
    }

    private async Task CopyAsync(DeviceCardViewModel card, string text, string shown)
        => ShowOnCard(card, await CopyTextAsync(text) ? shown : L.Get("copy_failed"));

    /// <summary>카드 아래에 잠깐 보인다.</summary>
    private void ShowOnCard(DeviceCardViewModel card, string shown)
    {
        foreach (var other in Devices.Where(c => c.HasCopied)) other.CopiedText = "";
        card.CopiedText = shown;
        _copiedTimer?.Dispose();
        _copiedTimer = _deps.Time.CreateTimer(_ => _deps.Post(() => card.CopiedText = ""), null, CopiedFor, Timeout.InfiniteTimeSpan);
    }

    public void BeginEdit(DeviceCardViewModel card)
    {
        CommitPendingEdit();
        card.EditText = card.Alias;
        card.IsEditing = true;
    }

    public void CommitEdit(DeviceCardViewModel card)
    {
        if (!card.IsEditing) return;
        var alias = AliasText.Normalize(card.EditText);
        card.IsEditing = false;
        if (alias == card.Alias) return;
        card.Alias = alias;
        if (alias.Length == 0) _data.Aliases.Remove(card.MacText);
        else _data.Aliases[card.MacText] = alias;
        Changed();
    }

    public void CancelEdit(DeviceCardViewModel card) => card.IsEditing = false;

    public void CommitPendingEdit()
    {
        foreach (var card in Devices.Where(c => c.IsEditing).ToList()) CommitEdit(card);
    }

    public async Task ToggleReservationAsync(DeviceCardViewModel card)
    {
        var mac = card.MacText;
        if (!_data.Reservations.Remove(mac))
        {
            if (card.Address is null) return;
            var ip = card.IpText;
            // 한 IP는 한 장비에만 예약한다
            foreach (var other in _data.Reservations.Where(p => p.Value == ip).Select(p => p.Key).ToList())
                _data.Reservations.Remove(other);
            _data.Reservations[mac] = ip;
        }
        RefreshReservations();
        Changed();
        await PushReservationsAsync();
    }

    private void RefreshReservations()
    {
        foreach (var card in Devices)
        {
            card.IsReserved = _data.Reservations.ContainsKey(card.MacText);
            card.Refresh();
        }
    }

    private async Task PushReservationsAsync()
    {
        if (!IsActive) return;
        var configs = _configs.Where(p => IsRowRunningOrStarting(p.Key)).Select(p => p.Value).ToList();
        if (configs.Count == 0) return;
        // 어댑터마다 자기 대역의 것만 쓴다
        var usable = new Dictionary<MacAddress, IPAddress>();
        foreach (var config in configs)
            foreach (var (mac, address) in UsableReservations(config)) usable[mac] = address;
        try { await Task.Run(() => _deps.Control.SetReservationsAsync(usable)); }
        catch (Exception e) { Trace.TraceWarning("Cannot set reservations: {0}", e.Message); }
    }

    public void Forget(DeviceCardViewModel card)
    {
        Stop(card.Mac, card);
        Cards.Remove(card);
        UpdateLinked();
        _lastGrant.Remove(card.Mac);
        _data.Leases.RemoveAll(r => r.Mac == card.MacText);
        _data.Aliases.Remove(card.MacText);
        _seen.Remove(card.Mac);
        Changed();
        Raise(nameof(IsEmpty));
        RaiseExport();
    }
}
