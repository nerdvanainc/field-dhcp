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
    VendorDatabase Vendors, TimeProvider Time, Action<Action> Post, INoticeSound? Sound = null, ITerminal? Terminal = null,
    bool? PausesTimeService = null);

public sealed record ConfirmRequest(string Title, string Message, string Risk, string Continue, string Cancel);

/// <summary>오른쪽 아래 알림 창의 한 칸. CopyText가 있으면 누를 때 복사한다.</summary>
public sealed record DeviceAlert(string Title, string Text, string Detail, string? CopyText, bool IsError);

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
    private List<(string? Adapter, SessionError Error)>? _collect; // _errorGate

    /// <summary>어댑터별 상태. Stopped인 어댑터는 없다.</summary>
    private readonly Dictionary<string, SessionState> _states = new();
    private readonly HashSet<string> _linkDown = [];
    private bool _restoring, _restorePending, _disposed;
    /// <summary>Windows 시간 서비스만 되돌리지 못한 상태. 다시 시작했다는 알림이 오면 풀린다.</summary>
    private bool _timeRestorePending;
    /// <summary>복원을 묻는 창이 떠 있다. 트레이의 [시작]도 막는다.</summary>
    private bool _offeringRestore;
    private DateTimeOffset _lastSound = DateTimeOffset.MinValue;

    public MainViewModel(AppData data, MainDependencies deps, CultureInfo ui)
    {
        _data = data;
        _deps = deps;
        _ui = ui;
        L = new UiText(Strings.ResolveLanguage(data.Settings.Language, ui));
        foreach (var (id, state) in deps.Control.States) _states[id] = state;
        InitializeAdapters();
        InitializeDevices();
        InitializeTftp();

        deps.Control.StateChanged += OnStateChanged;
        deps.Control.LeaseChanged += OnLeaseChanged;
        deps.Control.Activity += OnActivity;
        deps.Control.TimeServed += OnTimeServed;
        deps.Control.Notice += OnNotice;
        deps.Control.Error += OnError;
        deps.Adapters.Changed += OnAdaptersChanged;
        InitializeStatic();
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

    /// <summary>모든 어댑터를 합친 상태.</summary>
    public SessionState State => Combine(_states.Values);
    public bool IsActive => _starting || _states.Values.Any(IsActiveState);
    public bool IsRunning => _states.ContainsValue(SessionState.Running);
    public bool CanEditNetwork => !IsActive && !_restoring;
    public bool CanStart => CanEditNetwork && !_offeringRestore && CheckedRows.Any();
    public bool CanStop => IsActive && State != SessionState.Stopping;
    public bool CanRestore => (_restorePending || _timeRestorePending || State == SessionState.Faulted) && CanEditNetwork;
    /// <summary>시간 서버를 쓰는 동안 시간 서비스를 멈추는 OS(Windows)다.</summary>
    internal bool PausesTimeService => _deps.PausesTimeService ?? OperatingSystem.IsWindows();
    public bool AddressLocked => StaticAddress(SelectedAdapter?.Info) is not null;
    public bool CanEditAddress => CanEditNetwork && !AddressLocked;

    private static bool IsActiveState(SessionState state) => state is SessionState.Checking or SessionState.Starting
        or SessionState.Running or SessionState.Stopping;

    internal SessionState StateOf(string id) => _states.GetValueOrDefault(id);
    private bool IsRowRunningOrStarting(string id) => IsActiveState(StateOf(id));
    internal bool IsRowActive(string id) => IsRowRunningOrStarting(id) || _startingId == id || _queue.Contains(id);

    private int RunningCount => _states.Values.Count(s => s == SessionState.Running);
    /// <summary>둘 이상 동작 중이면 카드, 알림, 진단에 어댑터 이름을 붙인다.</summary>
    private bool ShowNames => RunningCount > 1;

    public string StateText
    {
        get
        {
            var text = StateLabel(State) ?? (_starting ? L.StateChecking : L.StateStopped);
            var many = Math.Max(CheckedRows.Count(), RunningCount);
            return State == SessionState.Running && many > 1 ? L.Format("state_count", text, RunningCount, many) : text;
        }
    }

    private string? StateLabel(SessionState state) => state switch
    {
        SessionState.Checking => L.StateChecking,
        SessionState.Starting => L.StateStarting,
        SessionState.Running => L.StateRunning,
        SessionState.Stopping => L.StateStopping,
        SessionState.Faulted => L.StateFaulted,
        _ => null,
    };

    internal string StatusOf(AdapterItem row)
    {
        var state = StateOf(row.Id);
        if (IsActiveState(state)) return StateLabel(state)!;
        if (_startingId == row.Id) return L.StateChecking;
        if (_queue.Contains(row.Id)) return L.StateQueued;
        if (state == SessionState.Faulted) return L.StateFaulted;
        return row.Errors.Count > 0 ? L.StateFailed : "";
    }

    /// <summary>어댑터를 여러 개 고르면 부여 범위와 고정 IP 안내를 줄마다 보인다.</summary>
    internal string DetailOf(AdapterItem row)
    {
        if (!row.Checked || CheckedRows.Count() < 2) return "";
        if (row.IsRunning && _configs.TryGetValue(row.Id, out var c)) return L.Format("range", c.PoolFirst, c.PoolLast);
        return HadStatic(row) ? L.StaticHint : "";
    }

    public string SubText
    {
        get
        {
            if (CheckedRows.Count() > 1) return "";
            if (SelectedAdapter is { IsRunning: true } row && _configs.TryGetValue(row.Id, out var c))
                return L.Format("range", c.PoolFirst, c.PoolLast);
            return SelectedAdapter is { } selected && HadStatic(selected) ? L.StaticHint : "";
        }
    }

    /// <summary>사용자가 정한 고정 IP가 있는지. 되돌리기 전에는 서버가 넣은 주소도 고정 IP로 보여 시작하기 전의 것을 본다.</summary>
    private bool HadStatic(AdapterItem row)
        => StaticAddress(StateOf(row.Id) != SessionState.Stopped && _before.TryGetValue(row.Id, out var before) ? before : row.Info) is not null;

    private void RaiseState()
    {
        foreach (var card in Devices) RefreshCard(card);
        UpdateLinked();
        var many = CheckedRows.Count() > 1 || RunningCount > 1;
        foreach (var message in Messages)
        {
            var row = Row(message.AdapterId);
            message.Source = message.AdapterId is { } id && (many || row is not { Checked: true }) ? NameOf(id) : "";
            // 줄에 보이는 것은 위에 또 쌓지 않는다. 복사할 것이 있으면 남긴다
            message.OnRow = row is { Checked: true } && row.Errors.Contains(message) && !message.CanCopy;
        }
        UpdateAdvice();
        foreach (var row in Adapters) row.Refresh();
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
        var wasRunning = StateOf(adapterId) == SessionState.Running;
        // 상태를 바꾸기 전에 골라야 이 어댑터의 장비를 알 수 있다
        var stopped = changed != SessionState.Running ? DevicesOn(adapterId) : [];
        if (changed == SessionState.Stopped) _states.Remove(adapterId);
        else _states[adapterId] = changed;
        if (changed != SessionState.Running)
        {
            StopScans(adapterId, stopped);
            StaticStopped(adapterId, changed);
            // 시간 서버나 TFTP만의 문제는 멈춘 줄을 실패로 보이게 하지 않는다. 이유는 위의 목록에 남는다
            if (wasRunning) Row(adapterId)?.Errors.RemoveAll(e => SideServerErrors.Contains(e.Code));
            _linkDown.Remove(adapterId);
            Remove(NoticeCodes.LinkDown, adapterId);
            StopAdvice(adapterId);
        }
        else if (!wasRunning)
        {
            if (Row(adapterId) is { } row) ClearRowErrors(row);
            StartAdvice(adapterId);
        }
        RaiseState();
        if (wasActive && !IsActive) _ = RefreshAdaptersAsync();
    });

    // ---- 복원 ----

    public async Task CheckRestoreAsync()
    {
        if (!_deps.Restore.Exists) return;
        var detail = "";
        var time = false;
        var addresses = true;
        try
        {
            var entries = _deps.Restore.Load();
            // 방화벽 규칙만 남은 어댑터는 이름이 파일에 없다
            var rules = _deps.Restore.FirewallAdapters.Where(id => entries.All(s => s.AdapterId != id)).ToList();
            detail = string.Join(", ", entries.Select(s => s.AdapterName).Concat(rules.Select(NameOf)));
            time = _deps.Restore.TimeServiceStopped;
            addresses = entries.Count > 0 || rules.Count > 0 || !time;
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
        _restorePending = addresses;
        _timeRestorePending = time;
        var offer = !time ? "restore_offer" : addresses ? "restore_offer_both" : "restore_offer_time";
        var accepted = false;
        _offeringRestore = true;
        try
        {
            RaiseState();
            accepted = Confirm is not null && await Confirm(new ConfirmRequest(L.RestoreTitle,
                L.Format(offer, detail).TrimEnd(), L.Get(offer + "_risk"), L.Restore, L.Cancel));
        }
        finally
        {
            _offeringRestore = false;
            RaiseState();
        }
        if (accepted) await RestoreAsync();
    }

    public async Task RestoreAsync()
    {
        if (!CanRestore) return;
        Messages.Clear();
        foreach (var row in Adapters) row.Errors.Clear();
        _restoring = true;
        RaiseState();
        try
        {
            if (await Task.Run(() => _deps.Control.RestoreAsync())) _restorePending = _timeRestorePending = false;
        }
        catch (Exception e)
        {
            Trace.TraceError("Restore failed: {0}", e);
            ShowError(null, new SessionError(ErrorCodes.RestoreFailed, [e.GetType().Name]), alert: true);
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
        if (_starting && adapterId is null && LaunchErrors.Contains(error.Code)) _launchFailed = true;
        lock (_errorGate)
        {
            // 시작 중의 오류는 모았다가 확인 창을 띄울지 정한 뒤 보인다
            // 시간 서비스를 되돌리지 못한 것은 모으지 않는다. 다시 시작했다는 알림과 순서가 바뀌면 안 되고,
            // 확인 창에서 시작을 그만두어도 남아야 한다
            if (error.Code != ErrorCodes.TimeServiceStartFailed && _collect is not null && _startingId is { } starting && (adapterId is null || adapterId == starting)
                && _deps.Control.GetState(starting) != SessionState.Running)
            {
                _collect.Add((adapterId, error));
                return;
            }
        }
        _deps.Post(() => ShowError(adapterId, error, alert: true));
    }

    private void ShowError(string? adapterId, SessionError error, bool alert)
    {
        if (_disposed || TakeStaticError(adapterId, error)) return;
        if (error.Code == ErrorCodes.RestoreFailed) _restorePending = true;
        var startFailed = error.Code == ErrorCodes.TimeServiceStartFailed;
        if (startFailed)
        {
            _timeRestorePending = true;
            // 멈췄다는 안내의 "중지하면 다시 시작합니다"는 더는 맞지 않는다
            Remove(NoticeCodes.TimeServiceStopped);
        }
        var message = new MessageViewModel(MessageKind.Error, error.Code, error.Args, L, adapterId);
        // 서버가 멈춘 뒤의 듣기와 임시 IP 문제는 줄에 남기면 시작 실패처럼 보인다
        if (Row(adapterId) is { Checked: true } row
            && (!StaticSideErrors.Contains(error.Code) || StateOf(row.Id) == SessionState.Running))
            Fail(row, message);
        else Add(message);
        // 사용자가 누르지 않았는데 멈추는 경우는 창을 보고 있지 않을 수 있다
        // 시간 서비스를 되돌리지 못한 것은 중지하는 중에 생기므로 언제나 알린다
        if (alert && (startFailed || (IsRunning && !_stopRequested
            && error.Code is not (ErrorCodes.ConfigInvalid or ErrorCodes.TooManyReservations))))
        {
            var detail = adapterId is not null && ShowNames ? Join(NameOf(adapterId), message.Detail) : message.Detail;
            Notify(new DeviceAlert(L.AlertError, message.Text, detail, null, true));
        }
        RaiseState();
    }

    private static string Join(string first, string second) => second.Length > 0 ? first + "\n" + second : first;

    private void OnNotice(string? adapterId, SessionNotice notice)
    {
        // 시작이 돌아오기 전에 표시해야 남은 어댑터를 시작하지 않는다
        if (notice.Code == NoticeCodes.ElevationCancelled && _starting) _launchFailed = true;
        _deps.Post(() => ShowNotice(adapterId, notice));
    }

    private void ShowNotice(string? adapterId, SessionNotice notice)
    {
        if (_disposed || TakeStaticNotice(adapterId, notice)) return;
        switch (notice.Code)
        {
            case NoticeCodes.LinkDown:
                if (adapterId is not null) _linkDown.Add(adapterId);
                LinkChanged(adapterId, false);
                break;
            case NoticeCodes.LinkUp:
                if (adapterId is not null) _linkDown.Remove(adapterId);
                Remove(NoticeCodes.LinkDown, adapterId);
                LinkChanged(adapterId, true);
                RaiseState();
                RescanDiscarded(adapterId);
                return;
            case NoticeCodes.RestorePending:
                _restorePending = true;
                break;
            case NoticeCodes.TimeServiceRestarted:
                _timeRestorePending = false;
                Remove(NoticeCodes.TimeServiceStopped);
                Remove(ErrorCodes.TimeServiceStartFailed);
                break;
            case NoticeCodes.NothingToRestore:
                _restorePending = _timeRestorePending = false;
                Remove(ErrorCodes.RestoreFailed, adapterId);
                break;
            case NoticeCodes.Restored or NoticeCodes.RestoredLeftover:
                _restorePending = false;
                Remove(ErrorCodes.RestoreFailed, adapterId);
                break;
        }
        Add(new MessageViewModel(MessageKind.Notice, notice.Code, notice.Args, L, adapterId));
        RaiseState();
    }

    private MessageViewModel AppMessage(string? adapterId, string code, params string[] args)
        => new(MessageKind.App, code, args, L, adapterId);

    /// <summary>PC의 시간 서비스에 관한 것. 다른 알림에 밀려나지 않게 위에 둔다.</summary>
    private static bool IsTimeService(MessageViewModel message) => message.Code is NoticeCodes.TimeServiceStopped
        or NoticeCodes.TimeServiceRestarted or ErrorCodes.TimeServiceStartFailed;

    /// <summary>DHCP는 동작하고 함께 켠 서버만 끈 것.</summary>
    private static readonly string[] SideServerErrors =
    [
        ErrorCodes.TimeServiceStopFailed, ErrorCodes.TimePortInUse, ErrorCodes.TimeFirewallFailed, ErrorCodes.TimeServerFailed,
        ErrorCodes.TftpPortInUse, ErrorCodes.TftpFirewallFailed, ErrorCodes.TftpServerFailed, ErrorCodes.TftpFolderInvalid,
    ];

    /// <summary>같은 어댑터의 같은 알림은 새것 하나만 둔다.</summary>
    private void Add(MessageViewModel message)
    {
        Remove(message.Code, message.AdapterId);
        // 시간 서비스의 것은 맨 위에 생긴 순서대로 두어 스크롤하지 않아도 보이게 한다
        var pinned = Messages.TakeWhile(IsTimeService).Count();
        if (IsTimeService(message)) Messages.Insert(pinned++, message);
        else Messages.Add(message);
        var limit = Math.Max(4, 2 * CheckedRows.Count());
        while (Messages.Count > limit && Messages.Count > pinned) Messages.RemoveAt(pinned);
    }

    /// <summary>어댑터의 실패 이유. 줄에도 보이고 목록에도 남는다.</summary>
    private void Fail(AdapterItem row, MessageViewModel message)
    {
        Add(message);
        row.Errors.Add(message);
    }

    private void Remove(string code, string? adapterId = null)
    {
        for (var i = Messages.Count - 1; i >= 0; i--)
            if (Messages[i].Code == code && Messages[i].AdapterId == adapterId) Messages.RemoveAt(i);
        Row(adapterId)?.Errors.RemoveAll(e => e.Code == code);
    }

    private void ClearRowErrors(AdapterItem row)
    {
        foreach (var error in row.Errors) Messages.Remove(error);
        row.Errors.Clear();
    }

    public void Dismiss(MessageViewModel message) => Messages.Remove(message);

    /// <summary>저장 파일처럼 화면 쪽에서 생긴 문제.</summary>
    public void Report(string code)
    {
        Add(AppMessage(null, code));
        RaiseState();
    }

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
        _deps.Control.TimeServed -= OnTimeServed;
        _deps.Control.Notice -= OnNotice;
        _deps.Control.Error -= OnError;
        _deps.Adapters.Changed -= OnAdaptersChanged;
        _expiry.Dispose();
        DisposeStatic();
        DisposeAdvice();
        DisposeDevices();
        DisposeTftp();
    }
}
