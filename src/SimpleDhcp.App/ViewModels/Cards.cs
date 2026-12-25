using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.App.ViewModels;

/// <summary>목록의 카드 하나. 고정 IP로 찾은 장비 카드도 여기서 갈라진다.</summary>
public abstract class CardViewModel(MacAddress mac) : ObservableObject
{
    public MacAddress Mac { get; } = mac;
    public string MacText => Mac.ToString();
}

public sealed class ServiceViewModel
{
    public ServiceViewModel(ServiceInfo info, UiText l)
    {
        Info = info;
        var name = info.Kind == ServiceKind.Unknown ? "" : Strings.Get("service." + info.Kind.ToString().ToLowerInvariant(), l.Language);
        var port = info.Port.ToString(CultureInfo.InvariantCulture);
        Label = name.Length == 0 ? port : KnownPorts.Guess(info.Port) == info.Kind && IsMainPort(info) ? name : name + " " + port;
        // 추정한 것은 색뿐 아니라 글자로도 구분한다
        if (!info.Confirmed) Label += " ?";
        var tip = port + " · " + (info.Confirmed ? l.TipConfirmed : l.TipGuess);
        if (info.Detail is { Length: > 0 } detail) tip += "\n" + detail;
        if (info.Kind is ServiceKind.Http or ServiceKind.Https) tip += "\n" + l.TipOpen;
        if (info.Kind is ServiceKind.Ssh or ServiceKind.Telnet) tip += "\n" + l.TipCommand;
        Tip = tip;
    }

    private static bool IsMainPort(ServiceInfo info)
        => info.Port is 21 or 22 or 23 or 80 or 102 or 443 or 502 or 554 or 1883 or 4840 or 5900 or 9100 or 44818;

    public ServiceInfo Info { get; }
    public string Label { get; }
    public string Tip { get; }
    public bool Confirmed => Info.Confirmed;
    public bool Guessed => !Info.Confirmed;
    public bool IsActionable => Info.Kind is ServiceKind.Http or ServiceKind.Https or ServiceKind.Ssh or ServiceKind.Telnet;
}

public enum ScanState { None, Waiting, Scanning, Done, Discarded, Failed }

/// <summary>DHCP로 IP를 준 장비.</summary>
public sealed partial class DeviceCardViewModel(MacAddress mac, UiText l) : CardViewModel(mac)
{
    public UiText L { get; private set; } = l;
    public IPAddress? Address { get; internal set; }
    public string IpText => Address?.ToString() ?? "";
    public string Vendor { get; internal set; } = "";
    public string HostName { get; internal set; } = "";
    public bool HasHostName => HostName.Length > 0;
    public DateTimeOffset GrantedAt { get; internal set; }
    public DateTimeOffset ExpiresAt { get; internal set; }
    public bool IsOffline { get; internal set; }
    public bool IsReserved { get; internal set; }
    /// <summary>MAC, 제조사 줄.</summary>
    public string MacLine => Vendor.Length > 0 ? MacText + " · " + Vendor : MacText;
    /// <summary>이 장비에 IP를 준 어댑터. 저장 파일에서 불러온 것은 모른다(null).</summary>
    public string? AdapterId { get; internal set; }
    /// <summary>둘 이상 동작 중일 때 보이는 이름.</summary>
    public string AdapterName { get; internal set; } = "";
    public bool HasAdapterName => AdapterName.Length > 0;
    public string GrantedText => IsStatic ? FoundText : L.Format("granted", GrantedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
        + (IsOffline ? " · " + L.Offline : "");
    /// <summary>시간 서버에서 마지막으로 시각을 받아 간 때. 저장하지 않는다.</summary>
    public string TimeText { get; private set; } = "";
    public bool HasTimeText => TimeText.Length > 0;
    private DateTimeOffset? _timeServedAt;
    /// <summary>보이는 문구가 달라질 때만 알린다. 요청이 잦아도 1초에 한 번보다 자주 바뀌지 않는다.</summary>
    internal void TimeServed(DateTimeOffset at)
    {
        _timeServedAt = at;
        var text = FormatTime();
        if (text == TimeText) return;
        TimeText = text;
        Raise(nameof(TimeText));
        Raise(nameof(HasTimeText));
    }
    private string FormatTime() => _timeServedAt is { } at
        ? L.Format("time_served", at.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
        : "";
    public string ReserveMenuText => IsReserved ? L.MenuUnreserve : L.MenuReserve;

    private string _alias = "", _editText = "", _copied = "";
    private bool _editing;
    public string Alias { get => _alias; internal set { _alias = value; Raise(""); } }
    public bool ShowAlias => !IsEditing && Alias.Length > 0;
    public bool ShowAddAlias => !IsEditing && Alias.Length == 0;
    public bool IsEditing { get => _editing; internal set { _editing = value; Raise(""); } }
    public string EditText { get => _editText; set => Set(ref _editText, value ?? ""); }
    public string CopiedText { get => _copied; internal set { _copied = value; Raise(""); } }
    public bool HasCopied => CopiedText.Length > 0;

    internal ServiceBook Book { get; } = new();
    public ObservableCollection<ServiceViewModel> Services { get; } = [];
    public bool HasServices => Services.Count > 0;

    internal Func<string> SshUser { get; init; } = () => "";
    /// <summary>카드 메뉴의 "접속 명령 복사"에 넣는 SSH와 TELNET 명령.</summary>
    public IReadOnlyList<string> Commands => Address is { } address
        ? Services.Select(s => ServiceCommands.Command(address, s.Info, SshUser())).OfType<string>().ToList()
        : [];
    public bool HasCommands => Commands.Count > 0;

    internal ScanState Scan;
    internal DateTimeOffset ScannedAt;
    /// <summary>동작 중이라 확인할 수 있는지.</summary>
    public bool CanScan { get; internal set; }
    public bool IsFullScanning { get; internal set; }
    public bool IsRechecking { get; internal set; }
    public int FullPercent { get; internal set; }
    internal bool FullStarted;
    internal CancellationTokenSource? FullCancel;
    /// <summary>주소가 바뀌거나 기록을 지우면 이 장비의 작업을 취소한다.</summary>
    internal CancellationTokenSource Work = new();
    internal readonly SemaphoreSlim Gate = new(1, 1);
    public bool CanStartFullScan => CanScan && !IsFullScanning;
    public bool CanRecheck => CanScan && !IsFullScanning && !IsRechecking;

    public bool HasScanText => ScanText.Length > 0;

    public string ScanText => IsFullScanning
        ? (FullStarted ? L.Format("scan_full", FullPercent) : L.ScanFullWaiting)
        : Scan switch
        {
            ScanState.Waiting => L.ScanWaiting,
            ScanState.Scanning => L.ScanRunning,
            ScanState.Done => L.Format("scan_done", ScannedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
            ScanState.Discarded => L.ScanDiscarded,
            ScanState.Failed => L.ScanFailed,
            _ => "",
        };

    internal void CancelWork()
    {
        Work.Cancel();
        Work = new CancellationTokenSource();
        FullCancel?.Cancel();
    }

    internal void SyncServices()
    {
        var latest = Book.Services;
        // 같으면 두어야 누르려던 단추가 바뀌지 않는다
        if (!latest.SequenceEqual(Services.Select(s => s.Info)))
        {
            Services.Clear();
            foreach (var info in latest) Services.Add(new ServiceViewModel(info, L));
        }
        Raise("");
    }

    internal void Refresh() => Raise("");

    internal void ApplyLanguage(UiText text)
    {
        L = text;
        TimeText = FormatTime();
        Services.Clear();
        SyncServices();
    }
}
