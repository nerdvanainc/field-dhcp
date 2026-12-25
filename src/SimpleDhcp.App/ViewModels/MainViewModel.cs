using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Text;
using SimpleDhcp.Core.Vendors;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

public sealed record MainDependencies(
    IServerControl Control, IAdapterProvider Adapters, IRestoreStore Restore, IPortScan Scanner,
    VendorDatabase Vendors, TimeProvider Time, Action<Action> Post, INoticeSound? Sound = null, ITerminal? Terminal = null);

public sealed record ConfirmRequest(string Title, string Message, string Risk, string Continue, string Cancel);

/// <summary>오른쪽 아래 알림 창의 한 칸. CopyText가 있으면 누를 때 복사한다.</summary>
public sealed record DeviceAlert(string Title, string Text, string Detail, string? CopyText, bool IsError);

/// <summary>어댑터 선택 목록의 한 줄.</summary>
public sealed class AdapterItem(AdapterInfo info, string label) : ObservableObject
{
    public AdapterInfo Info { get; internal set; } = info;
    public string Id => Info.Id;
    public string Label { get; private set; } = label;

    internal void Update(AdapterInfo latest, string text)
    {
        Info = latest;
        if (Label == text) return;
        Label = text;
        Raise(nameof(Label));
    }

    public override string ToString() => Label;
}

/// <summary>
/// 메인 창의 상태. 모든 멤버는 화면 스레드에서 부른다. 서버, 어댑터, 스캔, 타이머의 알림은 Post로 옮겨 받는다.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan ExpiryCheck = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SoundGap = TimeSpan.FromSeconds(2);

    private readonly AppData _data;
    private readonly MainDependencies _deps;
    private readonly CultureInfo _ui;
    private readonly ITimer _expiry;
    private readonly Lock _errorGate = new();
    private List<SessionError>? _collect; // _errorGate

    /// <summary>어댑터별 상태. 화면은 아직 하나로 합쳐서 보인다.</summary>
    private readonly Dictionary<string, SessionState> _states = new();
    private SessionState _state;
    private string? _startingId;
    private bool _starting, _stopRequested, _restoring, _restorePending, _linkDown, _disposed;
    private AdapterItem? _selected;
    private string _addressText = "", _prefixText = "24";
    private readonly Dictionary<string, (string Address, string Prefix)> _typed = new();
    private DhcpServerConfig? _runningConfig;
    private DateTimeOffset _lastSound = DateTimeOffset.MinValue;

    public MainViewModel(AppData data, MainDependencies deps, CultureInfo ui)
    {
        _data = data;
        _deps = deps;
        _ui = ui;
        L = new UiText(Strings.ResolveLanguage(data.Settings.Language, ui));
        foreach (var (id, state) in deps.Control.States) _states[id] = state;
        _state = Combine(_states.Values);
        _advisor = new ConnectionAdvisor(deps.Time);
        InitializeDevices();

        deps.Control.StateChanged += OnStateChanged;
        deps.Control.LeaseChanged += OnLeaseChanged;
        deps.Control.Activity += OnActivity;
        deps.Control.Notice += OnNotice;
        deps.Control.Error += OnError;
        deps.Adapters.Changed += OnAdaptersChanged;
        _expiry = deps.Time.CreateTimer(_ => deps.Post(RefreshCards), null, ExpiryCheck, ExpiryCheck);
    }

    public event Action<DeviceAlert>? Alert;
    /// <summary>저장할 내용이 바뀌었다.</summary>
    public event Action? DataChanged;

    public Func<ConfirmRequest, Task<bool>>? Confirm { get; set; }
    public Func<string, Task>? SetClipboard { get; set; }
    public Func<Uri, Task<bool>>? OpenUri { get; set; }

    public UiText L { get; private set; }
    public string Language => L.Language;
    public AppData Data => _data;
    public ObservableCollection<MessageViewModel> Messages { get; } = [];
    public ObservableCollection<AdapterItem> Adapters { get; } = [];

    // ---- 상태 ----

    public SessionState State => _state;
    public bool IsActive => _starting || _state is SessionState.Checking or SessionState.Starting
        or SessionState.Running or SessionState.Stopping;
    public bool IsRunning => _state == SessionState.Running;
    public bool CanEditNetwork => !IsActive && !_restoring;
    public bool CanStart => CanEditNetwork && _selected is not null;
    public bool CanStop => IsActive && _state != SessionState.Stopping;
    public bool CanRestore => (_restorePending || _state == SessionState.Faulted) && CanEditNetwork;
    public bool AddressLocked => StaticAddress(_selected?.Info) is not null;
    public bool CanEditAddress => CanEditNetwork && !AddressLocked;

    public string StateText => _state switch
    {
        SessionState.Checking => L.StateChecking,
        SessionState.Starting => L.StateStarting,
        SessionState.Running => L.StateRunning,
        SessionState.Stopping => L.StateStopping,
        SessionState.Faulted => L.StateFaulted,
        _ => _starting ? L.StateChecking : L.StateStopped,
    };

    public string SubText => IsRunning && _runningConfig is { } c ? L.Format("range", c.PoolFirst, c.PoolLast)
        : AddressLocked ? L.StaticHint : "";

    private void RaiseState()
    {
        foreach (var card in Devices) card.CanScan = IsRunning;
        foreach (var card in Devices) card.Refresh();
        Raise("");
    }

    /// <summary>동작 중인 것이 하나라도 있으면 그 상태가, 없으면 문제가 남은 상태가 앞선다.</summary>
    private static SessionState Combine(IEnumerable<SessionState> states)
    {
        ReadOnlySpan<SessionState> order =
            [SessionState.Running, SessionState.Stopping, SessionState.Starting, SessionState.Checking, SessionState.Faulted];
        var all = states.ToHashSet();
        foreach (var state in order)
            if (all.Contains(state)) return state;
        return SessionState.Stopped;
    }

    private void OnStateChanged(string adapterId, SessionState changed) => _deps.Post(() =>
    {
        if (_disposed) return;
        var wasActive = IsActive;
        var wasRunning = IsRunning;
        _states[adapterId] = changed;
        var state = _state = Combine(_states.Values);
        if (state != SessionState.Running)
        {
            StopScans();
            _linkDown = false;
            Remove(NoticeCodes.LinkDown);
            StopAdvice();
        }
        else if (!wasRunning) StartAdvice();
        RaiseState();
        if (wasActive && !IsActive) _ = RefreshAdaptersAsync();
    });

    // ---- 어댑터와 PC의 IP ----

    public AdapterItem? SelectedAdapter
    {
        get => _selected;
        set
        {
            // 목록이 바뀌는 동안 선택 상자가 null을 써 넣는다
            if (value is null || value == _selected) return;
            _selected = value;
            ApplyAddress();
            RaiseState();
        }
    }

    public string AddressText
    {
        get => _addressText;
        set
        {
            if (!Set(ref _addressText, value ?? "")) return;
            Remember();
        }
    }

    public string PrefixText
    {
        get => _prefixText;
        set
        {
            if (!Set(ref _prefixText, value ?? "")) return;
            Remember();
        }
    }

    private void Remember()
    {
        if (_selected is not null && CanEditAddress) _typed[_selected.Id] = (_addressText, _prefixText);
    }

    private static AdapterInfo? StaticAddress(AdapterInfo? a) => a is { Origin: AddressOrigin.Static, Address: not null } ? a : null;

    private void ApplyAddress()
    {
        // 동작 중에는 PC에 넣은 주소가 고정 IP처럼 보일 수 있어 건드리지 않는다
        if (_selected is null || IsActive) return;
        if (StaticAddress(_selected.Info) is { } fixedAddress)
        {
            _addressText = fixedAddress.Address!.ToString();
            _prefixText = fixedAddress.PrefixLength.ToString(CultureInfo.InvariantCulture);
        }
        else if (_typed.TryGetValue(_selected.Id, out var typed)) (_addressText, _prefixText) = typed;
        else (_addressText, _prefixText) = Suggest(_selected.Info);
    }

    private (string, string) Suggest(AdapterInfo adapter)
    {
        var others = Adapters.Select(a => a.Info).Where(a => a.Id != adapter.Id).ToList();
        var settings = _data.Settings;
        if (settings.AdapterId == adapter.Id && ParseAddress(settings.ServerAddress) is { } saved
            && !others.Any(o => o.Address is { AddressFamily: AddressFamily.InterNetwork } used
                && o.PrefixLength is > 0 and <= 32 && Ipv4.Overlaps(saved, settings.PrefixLength, used, o.PrefixLength)))
            return (settings.ServerAddress, settings.PrefixLength.ToString(CultureInfo.InvariantCulture));
        return (DhcpConfigRules.SuggestServer(others).ToString(), "24");
    }

    internal static IPAddress? ParseAddress(string? text)
        => IPAddress.TryParse(text?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
           && ip.ToString() == text!.Trim() ? ip : null;

    /// <summary>지금 화면에 있는 PC의 IP와 접두사. 쓸 수 없는 값이면 null.</summary>
    internal (IPAddress Address, int Prefix)? ServerSetting
        => ParseAddress(_addressText) is { } address
           && int.TryParse(_prefixText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
           && prefix is >= 8 and <= 30 ? (address, prefix) : null;

    private void OnAdaptersChanged() => _deps.Post(() => _ = RefreshAdaptersAsync());

    public async Task RefreshAdaptersAsync()
    {
        IReadOnlyList<AdapterInfo> list;
        try
        {
            // OS 명령을 쓰는 곳이 있어 화면 스레드 밖에서 읽는다
            list = await Task.Run(_deps.Adapters.GetAdapters);
        }
        catch (Exception e)
        {
            Trace.TraceWarning("Cannot list adapters: {0}", e.Message);
            return;
        }
        if (_disposed) return;
        ApplyAdapters(list);
    }

    private void ApplyAdapters(IReadOnlyList<AdapterInfo> list)
    {
        var sorted = list.OrderBy(a => a.IsVirtual).ThenByDescending(a => a.IsWired).ThenByDescending(a => a.IsUp)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (sorted.Select(a => a.Id).SequenceEqual(Adapters.Select(a => a.Id)))
        {
            for (var i = 0; i < sorted.Count; i++) Adapters[i].Update(sorted[i], Describe(sorted[i]));
        }
        else
        {
            var wanted = _selected?.Id ?? _data.Settings.AdapterId;
            var keep = _selected;
            Adapters.Clear();
            foreach (var a in sorted) Adapters.Add(new AdapterItem(a, Describe(a)));
            var next = Adapters.FirstOrDefault(a => a.Id == wanted);
            // 동작 중에 어댑터가 잠깐 사라져도 다른 것으로 바꾸지 않는다
            _selected = next ?? (IsActive ? keep : Adapters.FirstOrDefault());
        }
        ApplyAddress();
        UpdateSpeed();
        RaiseState();
    }

    private string Describe(AdapterInfo a)
        => $"{a.Name} ({(a.IsVirtual ? L.Virtual : a.IsWired ? L.Wired : L.Wireless)} · {(a.IsUp ? L.Up : L.Down)})";

    // ---- 시작과 중지 ----

    public async Task StartAsync()
    {
        if (!CanStart) return;
        var adapter = _selected!.Info;
        Messages.Clear();
        if (BuildConfig(out var notes) is not { } config)
        {
            RaiseState();
            return;
        }
        var settings = _data.Settings;
        settings.AdapterId = adapter.Id;
        settings.ServerAddress = config.ServerAddress.ToString();
        settings.PrefixLength = config.PrefixLength;
        Changed();

        _runningConfig = config;
        _startingId = adapter.Id;
        _startedWith = Snapshot();
        var request = new SessionRequest(adapter.Id, config, KnownLeases());
        _stopRequested = false;
        _starting = true;
        RaiseState();
        try
        {
            while (true)
            {
                foreach (var note in notes) Add(note);
                var (ok, errors) = await AttemptAsync(request);
                if (_disposed) return;
                var ask = ok || _stopRequested ? null : errors.FirstOrDefault(e =>
                    (e.Code == ErrorCodes.ConnectedNetwork && !request.AllowConnectedNetwork)
                    || (e.Code == ErrorCodes.Unverified && !request.AllowUnverified));
                if (ask is null)
                {
                    foreach (var error in errors)
                        if (!(_stopRequested && error.Code is ErrorCodes.ConnectedNetwork or ErrorCodes.Unverified)) ShowError(error);
                    return;
                }
                if (!await AskAsync(ask) || _stopRequested || _disposed) return;
                request = ask.Code == ErrorCodes.ConnectedNetwork
                    ? request with { AllowConnectedNetwork = true }
                    : request with { AllowUnverified = true };
                Messages.Clear();
            }
        }
        finally
        {
            _starting = false;
            if (!_disposed)
            {
                RaiseState();
                if (!IsActive) await RefreshAdaptersAsync();
            }
        }
    }

    private async Task<(bool Ok, List<SessionError> Errors)> AttemptAsync(SessionRequest request)
    {
        var errors = new List<SessionError>();
        lock (_errorGate) _collect = errors;
        try
        {
            // 권한 요청 창이 떠 있는 동안 막힐 수 있다
            var ok = await Task.Run(() => _deps.Control.StartAsync(request));
            return (ok, errors);
        }
        catch (Exception e)
        {
            Trace.TraceError("Start failed: {0}", e);
            lock (_errorGate) errors.Add(new SessionError(ErrorCodes.StartFailed, [e.GetType().Name]));
            return (false, errors);
        }
        finally
        {
            lock (_errorGate) _collect = null;
        }
    }

    private Task<bool> AskAsync(SessionError error)
    {
        if (Confirm is null) return Task.FromResult(false);
        var connected = error.Code == ErrorCodes.ConnectedNetwork;
        var message = connected
            ? L.ConfirmConnected
            : L.Format("confirm_unverified", error.Args.Count > 0 ? "(" + error.Args[0] + ")" : "");
        return Confirm(new ConfirmRequest(L.ConfirmTitle, message,
            connected ? L.ConfirmConnectedRisk : L.ConfirmUnverifiedRisk, L.ConfirmContinue, L.Cancel));
    }

    public async Task StopAsync()
    {
        _stopRequested = true;
        try
        {
            await Task.Run(() => _deps.Control.StopAsync());
        }
        catch (Exception e)
        {
            Trace.TraceError("Stop failed: {0}", e);
        }
    }

    private IReadOnlyList<Lease> KnownLeases() => _data.Leases.Select(r => r.ToLease()).ToList();

    private DhcpServerConfig? BuildConfig(out List<MessageViewModel> notes)
    {
        notes = [];
        if (ServerSetting is not { } server)
        {
            Add(AppMessage("app.address-invalid"));
            return null;
        }
        var settings = _data.Settings;
        var config = DhcpConfigRules.CreateDefault(server.Address, server.Prefix) with
        {
            LeaseTime = TimeSpan.FromMinutes(settings.LeaseMinutes),
            SendGateway = settings.SendGateway,
            DnsServers = settings.Dns.Select(ParseAddress).OfType<IPAddress>().Take(8).ToList(),
        };
        if (DhcpConfigRules.Validate(config) is { } invalid)
        {
            Add(new MessageViewModel(MessageKind.Error, ErrorCodes.ConfigInvalid, [invalid], L));
            return null;
        }
        if (settings.PoolFirst.Length > 0 || settings.PoolLast.Length > 0)
        {
            var saved = ParseAddress(settings.PoolFirst) is { } first && ParseAddress(settings.PoolLast) is { } last
                ? config with { PoolFirst = first, PoolLast = last } : null;
            if (saved is not null && DhcpConfigRules.Validate(saved) is null) config = saved;
            else notes.Add(AppMessage("app.pool-fallback"));
        }
        var usable = UsableReservations(config);
        var skipped = _data.Reservations.Count - usable.Count;
        if (skipped > 0) notes.Add(AppMessage("app.reservations-skipped", skipped.ToString(CultureInfo.InvariantCulture)));
        return config with { Reservations = usable };
    }

    /// <summary>지금 대역에서 서버가 받아들이는 예약만 고른다.</summary>
    private Dictionary<MacAddress, IPAddress> UsableReservations(DhcpServerConfig config)
    {
        var result = new Dictionary<MacAddress, IPAddress>();
        var used = new HashSet<IPAddress>();
        foreach (var (mac, address) in _data.ReservationMap())
        {
            var one = config with { Reservations = new Dictionary<MacAddress, IPAddress> { [mac] = address } };
            if (DhcpConfigRules.Validate(one) is null && used.Add(address)) result[mac] = address;
        }
        return result;
    }

    // ---- 복원 ----

    public async Task CheckRestoreAsync()
    {
        if (!_deps.Restore.Exists) return;
        var detail = "";
        try
        {
            detail = string.Join(", ", _deps.Restore.Load().Select(s => s.AdapterName));
        }
        catch (InvalidDataException e)
        {
            Add(new MessageViewModel(MessageKind.Error, ErrorCodes.RestoreFileInvalid, [e.Message, _deps.Restore.FilePath], L));
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 읽을 권한이 없어도 권한 작업 쪽은 되돌릴 수 있다
            Trace.TraceWarning("Cannot read the restore file: {0}", e.Message);
        }
        _restorePending = true;
        RaiseState();
        if (Confirm is not null && await Confirm(new ConfirmRequest(L.RestoreTitle, L.Format("restore_offer", detail),
                L.RestoreOfferRisk, L.Restore, L.Cancel)))
            await RestoreAsync();
    }

    public async Task RestoreAsync()
    {
        if (!CanRestore) return;
        Messages.Clear();
        _restoring = true;
        RaiseState();
        try
        {
            if (await Task.Run(() => _deps.Control.RestoreAsync())) _restorePending = false;
        }
        catch (Exception e)
        {
            Trace.TraceError("Restore failed: {0}", e);
            ShowError(new SessionError(ErrorCodes.RestoreFailed, [e.GetType().Name]));
        }
        finally
        {
            _restoring = false;
            RaiseState();
        }
    }

    // ---- 오류와 알림 ----

    private void OnError(string? adapterId, SessionError error)
    {
        lock (_errorGate)
        {
            // 시작 중의 오류는 모았다가 확인 창을 띄울지 정한 뒤 보인다
            if (_collect is not null && _startingId is { } starting && _deps.Control.GetState(starting) != SessionState.Running)
            {
                _collect.Add(error);
                return;
            }
        }
        _deps.Post(() => ShowError(error));
    }

    private void ShowError(SessionError error)
    {
        if (_disposed) return;
        if (error.Code == ErrorCodes.RestoreFailed) _restorePending = true;
        var message = new MessageViewModel(MessageKind.Error, error.Code, error.Args, L);
        Add(message);
        // 사용자가 누르지 않았는데 멈추는 경우는 창을 보고 있지 않을 수 있다
        if (IsRunning && !_stopRequested && error.Code is not (ErrorCodes.ConfigInvalid or ErrorCodes.TooManyReservations))
            Notify(new DeviceAlert(L.AlertError, message.Text, message.Detail, null, true));
        RaiseState();
    }

    private void OnNotice(string? adapterId, SessionNotice notice) => _deps.Post(() =>
    {
        if (_disposed) return;
        switch (notice.Code)
        {
            case NoticeCodes.LinkDown:
                _linkDown = true;
                LinkChanged(false);
                break;
            case NoticeCodes.LinkUp:
                _linkDown = false;
                Remove(NoticeCodes.LinkDown);
                LinkChanged(true);
                return;
            case NoticeCodes.RestorePending:
                _restorePending = true;
                break;
            case NoticeCodes.Restored or NoticeCodes.RestoredLeftover or NoticeCodes.NothingToRestore:
                _restorePending = false;
                break;
        }
        Add(new MessageViewModel(MessageKind.Notice, notice.Code, notice.Args, L));
        RaiseState();
    });

    private MessageViewModel AppMessage(string code, params string[] args) => new(MessageKind.App, code, args, L);

    private void Add(MessageViewModel message)
    {
        Remove(message.Code);
        Messages.Add(message);
        while (Messages.Count > 4) Messages.RemoveAt(0);
    }

    private void Remove(string code)
    {
        for (var i = Messages.Count - 1; i >= 0; i--)
            if (Messages[i].Code == code) Messages.RemoveAt(i);
    }

    public void Dismiss(MessageViewModel message) => Messages.Remove(message);

    /// <summary>저장 파일처럼 화면 쪽에서 생긴 문제.</summary>
    public void Report(string code) => Add(AppMessage(code));

    /// <summary>화면 캡처용: 서버가 낸 것처럼 오류와 알림을 올린다.</summary>
    internal void ShowSample(string errorCode, string[] args, string noticeCode, string[] noticeArgs)
    {
        Add(new MessageViewModel(MessageKind.Error, errorCode, args, L));
        Add(new MessageViewModel(MessageKind.Notice, noticeCode, noticeArgs, L));
    }

    private void Notify(DeviceAlert alert)
    {
        Alert?.Invoke(alert);
        if (!_data.Settings.NotifySound) return;
        var now = _deps.Time.GetUtcNow();
        if (now - _lastSound < SoundGap) return;
        _lastSound = now;
        _deps.Sound?.Play();
    }

    /// <summary>설정 창의 [들어 보기]. 끈 상태에서도 들려준다.</summary>
    public void TestSound() => _deps.Sound?.Play();

    private void Changed() => DataChanged?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deps.Control.StateChanged -= OnStateChanged;
        _deps.Control.LeaseChanged -= OnLeaseChanged;
        _deps.Control.Activity -= OnActivity;
        _deps.Control.Notice -= OnNotice;
        _deps.Control.Error -= OnError;
        _deps.Adapters.Changed -= OnAdaptersChanged;
        _expiry.Dispose();
        StopAdvice();
        DisposeDevices();
    }
}
