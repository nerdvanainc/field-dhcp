using System.Diagnostics;
using System.Globalization;
using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>
/// 고정 IP 장비 찾기(설계 9장): 찾은 장비의 카드, 훑기, [연결], 임시 IP가 어댑터 목록에 보일 때의 처리.
/// </summary>
public sealed partial class MainViewModel
{
    private const int MinConnectPrefix = 16, MaxConnectPrefix = 30, GroupAlertsOver = 3, AlertAddresses = 5;
    /// <summary>중지한 뒤 어댑터 목록에 임시 IP가 늦게까지 남아 있을 수 있다고 보는 시간.</summary>
    private static readonly TimeSpan AddressLag = TimeSpan.FromSeconds(30);

    private static readonly string[] ConnectErrors =
    [
        ErrorCodes.ConnectInvalid, ErrorCodes.ConnectOverlap, ErrorCodes.ConnectLimit, ErrorCodes.ConnectFailed,
        ErrorCodes.StaticNotRunning,
    ];
    private static readonly string[] FindErrors =
    [
        ErrorCodes.FindBusy, ErrorCodes.FindInvalid, ErrorCodes.FindFailed, ErrorCodes.NoLink, ErrorCodes.StaticNotRunning,
    ];
    /// <summary>DHCP는 동작하는 채로 생기는 문제. 어댑터를 실패로 보이게 하지 않는다.</summary>
    private static readonly string[] StaticSideErrors = [ErrorCodes.ListenFailed, ErrorCodes.TemporaryRemoveFailed];

    private sealed record FindProblem(string AdapterId, MessageKind Kind, string Code, IReadOnlyList<string> Args);

    /// <summary>진행 중인 찾기.</summary>
    private sealed class FindRun
    {
        public readonly CancellationTokenSource Cancel = new();
        /// <summary>지금 훑는 어댑터. 확인 창을 띄우는 동안은 null.</summary>
        public string? Adapter;
        public FindProgress? Progress;
        public readonly HashSet<string> Searched = [];
        public readonly HashSet<MacAddress> Found = [];
        /// <summary>아직 알리지 않은 장비. 대역이 끝날 때 모아 알린다.</summary>
        public readonly List<DeviceCardViewModel> Pending = [];
        public readonly List<FindProblem> Problems = [];
        /// <summary>이유 없이 끝까지 훑지 못한 어댑터.</summary>
        public readonly List<string> Unfinished = [];
    }

    private sealed record FindReport(int Found, int Known, bool Cancelled, IReadOnlyList<FindProblem> Problems,
        IReadOnlyList<string> Unfinished, bool SearchedMany);

    private FindRun? _find;
    private FindReport? _report;

    /// <summary>서버가 도는 동안 알려 온 고정 IP 장비. 훑기는 이미 알린 것도 다시 알린다.</summary>
    private readonly HashSet<(string Adapter, MacAddress Mac, IPAddress Address)> _heard = [];
    /// <summary>[연결]에 성공한 (어댑터, 장비 IP).</summary>
    private readonly HashSet<(string, IPAddress)> _connected = [];
    /// <summary>[연결]로 PC에 넣은 주소.</summary>
    private readonly List<(string Adapter, IPAddress Address, int Prefix)> _added = [];
    /// <summary>플랫폼은 [연결]을 차례로 처리한다. 오류가 어느 카드의 것인지 알 수 있게 화면도 어댑터별로 하나씩 보낸다.</summary>
    private readonly Dictionary<string, SemaphoreSlim> _connectGates = [];
    private readonly Dictionary<string, DeviceCardViewModel> _connecting = [];

    /// <summary>시작하기 전의 어댑터 정보.</summary>
    private readonly Dictionary<string, AdapterInfo> _before = [];
    /// <summary>시작할 때 이미 쓰는 망에 연결되어 보인 어댑터.</summary>
    private readonly HashSet<string> _onNetwork = [];
    /// <summary>훑은 대역과 [연결]로 넣은 주소. 임시 IP가 어댑터의 대표 주소로 보일 때 가려낸다.</summary>
    private readonly Dictionary<string, List<IPAddress>> _swept = [], _temporary = [];
    /// <summary>지우지 못한 임시 IP. 목록에서 사라질 때까지 PC의 IP로 보지 않는다.</summary>
    private readonly HashSet<IPAddress> _stuck = [];
    private readonly Dictionary<string, DateTimeOffset> _stoppedAt = [];

    /// <summary>통신할 수 있는 고정 IP 장비의 사본. TFTP 전송 작업이 화면 스레드 밖에서 읽으므로 바꾸지 않고 새로 만든다.</summary>
    private volatile HashSet<(string, IPAddress)> _linked = [];

    private void InitializeStatic()
    {
        Tftp.IsLinkedDevice = (id, address) => _linked.Contains((id, address));
        _deps.Control.StaticDeviceFound += OnStaticFound;
        _deps.Control.FindProgressChanged += OnFindProgress;
    }

    private void DisposeStatic()
    {
        _deps.Control.StaticDeviceFound -= OnStaticFound;
        _deps.Control.FindProgressChanged -= OnFindProgress;
        _find?.Cancel.Cancel();
    }

    // ---- 다른 곳에서 묻는 것 ----

    /// <summary>
    /// 이 IP가 이 어댑터에서 통신할 수 있는 고정 IP 장비인가. [연결]한 장비와, 대역이 같아 [연결] 없이 쓰는 장비다.
    /// 다른 멤버처럼 화면 스레드에서 부른다. 서버를 중지하면 false다.
    /// </summary>
    public bool IsConnectedStaticDevice(string adapterId, IPAddress address)
        => StateOf(adapterId) == SessionState.Running
           && (_connected.Contains((adapterId, address))
               || Devices.Any(c => c.IsStatic && c.AdapterId == adapterId && c.StaticAddresses.Contains(address)
                   && Reachable(adapterId, address)));

    /// <summary>카드, [연결], 상태가 바뀔 때마다 부른다.</summary>
    private void UpdateLinked()
        => _linked = _connected.Concat(Devices.Where(c => c.IsStatic && c.AdapterId is not null)
                .SelectMany(c => c.StaticAddresses.Select(a => (c.AdapterId!, a))))
            .Where(p => IsConnectedStaticDevice(p.Item1, p.Item2)).ToHashSet();

    private bool Reachable(string adapterId, IPAddress address)
        => _connected.Contains((adapterId, address))
           || (_configs.TryGetValue(adapterId, out var c) && Ipv4.SameSubnet(address, c.ServerAddress, c.PrefixLength))
           || _added.Any(a => a.Adapter == adapterId && Ipv4.SameSubnet(address, a.Address, a.Prefix));

    // ---- 카드 ----

    private void OnStaticFound(string adapterId, StaticDevice device) => _deps.Post(() =>
    {
        if (_disposed || StateOf(adapterId) != SessionState.Running) return;
        var (mac, address) = (device.Mac, device.Address);
        if (_advisors.TryGetValue(adapterId, out var advisor)) advisor.StaticFound();
        UpdateAdvice();
        var card = Device(mac);
        var again = !_heard.Add((adapterId, mac, address));
        if (again && card is { IsStatic: true } && card.AdapterId == adapterId && card.StaticAddresses.Contains(address))
        {
            // 다시 응답한 것뿐이라 순서, 대표 IP, 확인 결과는 두고 마지막으로 본 때만 고친다
            card.GrantedAt = _deps.Time.GetUtcNow();
            card.IsOffline = false;
            RefreshCard(card);
            MarkSeen(mac);
            return;
        }
        var fresh = card is null;
        if (card is null)
        {
            card = NewCard(mac);
            Cards.Insert(0, card);
        }
        var moved = card.AdapterId is { } old && old != adapterId;
        var changed = !fresh && (!card.IsStatic || moved || !address.Equals(card.Address));
        if (!card.IsStatic || moved) card.StaticAddresses.Clear();
        if (changed)
        {
            _schedule.Cancel(mac);
            StartOver(card);
            card.ClearConnect();
            _lastGrant.Remove(mac);
        }
        card.StaticAddresses.Remove(address);
        card.StaticAddresses.Insert(0, address);
        var now = _deps.Time.GetUtcNow();
        if (card.FirstFoundAt == default) card.FirstFoundAt = now;
        card.IsStatic = true;
        card.IsOffline = false;
        card.AdapterId = adapterId;
        card.Address = address;
        card.GrantedAt = now;
        RefreshCard(card);
        UpdateLinked();
        MarkSeen(mac);
        // 같은 장비와 주소는 서버가 도는 동안 한 번만 온다. 올 때마다 IP를 부여했을 때처럼 확인한다
        ScanIfReachable(card, again: true);
        Raise(nameof(IsEmpty));

        if (_find is { } find && find.Adapter == adapterId)
        {
            find.Found.Add(mac);
            if (!find.Pending.Contains(card)) find.Pending.Add(card);
        }
        else Announce(card);
    });

    /// <summary>DHCP로 IP를 받았다. 고정 IP 장비 표시를 지운다.</summary>
    private static void LeaveStatic(DeviceCardViewModel card)
    {
        if (!card.IsStatic) return;
        card.IsStatic = false;
        card.StaticAddresses.Clear();
        card.ClearConnect();
    }

    private string? StaticOwner(DeviceCardViewModel card)
        => card.AdapterId is { } id && card.Address is { } address && StateOf(id) == SessionState.Running
           && Reachable(id, address) ? id : null;

    private void RefreshStatic(DeviceCardViewModel card)
    {
        if (!card.IsStatic || card.AdapterId is not { } id || card.Address is not { } address
            || StateOf(id) != SessionState.Running)
        {
            card.ShowConnect = false;
            card.PcAddress = "";
            return;
        }
        card.ShowConnect = !Reachable(id, address);
        if (!card.ShowConnect) card.ConnectFailure = null;
        var added = _added.FirstOrDefault(a => a.Adapter == id && Ipv4.SameSubnet(address, a.Address, a.Prefix));
        card.PcAddress = added.Address is null ? ""
            : string.Create(CultureInfo.InvariantCulture, $"{added.Address}/{added.Prefix}");
    }

    /// <summary>바로 통신할 수 있게 된 장비의 서비스를 DHCP 장비처럼 확인한다.</summary>
    private void ScanIfReachable(DeviceCardViewModel card, bool again = false)
    {
        if ((!again && card.Scan != ScanState.None) || card.Address is not { } address || StaticOwner(card) is null) return;
        card.Scan = ScanState.Waiting;
        card.Refresh();
        _schedule.Start(card.Mac, address);
    }

    // ---- 알림 ----

    private void Announce(DeviceCardViewModel card)
    {
        var name = card.Alias.Length > 0 ? card.Alias : card.HasHostName ? card.HostName : L.NewDevice;
        var detail = card.MacLine;
        if (ShowNames && card.AdapterId is { } id) detail = Join(NameOf(id), detail);
        Notify(new DeviceAlert(name, L.StaticAlert + " · " + card.IpText, detail, card.IpText, false));
    }

    /// <summary>훑으며 모인 것을 알린다. 많으면 한 칸으로 묶는다.</summary>
    private void FlushFound()
    {
        if (_find is not { Pending.Count: > 0 } find) return;
        var cards = find.Pending.ToList();
        find.Pending.Clear();
        if (cards.Count <= GroupAlertsOver)
        {
            foreach (var card in cards) Announce(card);
            return;
        }
        var list = string.Join(", ", cards.Take(AlertAddresses).Select(c => c.IpText)) + (cards.Count > AlertAddresses ? " …" : "");
        var detail = ShowNames && find.Adapter is { } id ? NameOf(id) : "";
        Notify(new DeviceAlert(L.Format("static_alert_many", cards.Count), list, detail, null, false));
    }

    // ---- 훑기 ----

    public bool IsFinding => _find is not null;
    public bool CanFind => IsRunning && !IsFinding;
    public bool ShowFindBar => IsRunning || IsFinding;
    public string FindButtonText => IsFinding ? L.Cancel : L.StaticFind;
    public bool CanPressFind => _find is { } find ? !find.Cancel.IsCancellationRequested : IsRunning;
    public bool HasFindStatus => FindStatusText.Length > 0;
    public bool HasFindResult => !IsFinding && _report is not null;

    /// <summary>진행 중이면 대역과 순번, 끝났으면 결과.</summary>
    public string FindStatusText
    {
        get
        {
            if (_find is { } find)
            {
                if (find.Cancel.IsCancellationRequested) return L.Get("static_cancelling");
                if (find.Progress is not { Subnet: { } subnet } progress) return L.Get("static_preparing");
                var text = L.Format("static_finding", subnet, progress.Index, progress.Total);
                return ShowNames && find.Adapter is { } id ? NameOf(id) + ": " + text : text;
            }
            if (_report is not { } report) return "";
            var lines = new List<string>();
            if (report.Cancelled) lines.Add(L.Get("static_cancelled"));
            // 다 훑지 못했으면 "장비가 없다"고 말하지 않는다
            else if (report.Found == 0 && report.Unfinished.Count == 0)
                lines.Add(report.Known > 0 ? L.Format("static_none_known", report.Known) : L.Get("static_none"));
            if (report.Found > 0) lines.Add(L.Format("static_found_count", report.Found));
            lines.AddRange(report.Unfinished.Select(id => report.SearchedMany || ShowNames
                ? NameOf(id) + ": " + L.Get("static_unfinished") : L.Get("static_unfinished")));
            lines.AddRange(report.Problems.Select(Describe));
            return string.Join("\n", lines);
        }
    }

    private string Describe(FindProblem problem)
    {
        var (text, detail) = problem.Kind == MessageKind.Error
            ? CodeText.Error(problem.Code, problem.Args, Language)
            : CodeText.Notice(problem.Code, problem.Args, Language);
        if (detail is not null) text += " (" + detail + ")";
        return ShowNames ? NameOf(problem.AdapterId) + ": " + text : text;
    }

    public void DismissFindResult()
    {
        _report = null;
        RaiseState();
    }

    public void CancelFind()
    {
        if (_find is not { } find || find.Cancel.IsCancellationRequested) return;
        find.Cancel.Cancel();
        RaiseState();
    }

    /// <summary>동작 중인 어댑터를 하나씩 훑는다. 함께 훑으면 같은 대역을 서로 건너뛴다.</summary>
    /// <param name="adapterId">진단 줄의 단추는 그 어댑터만 훑는다.</param>
    public async Task FindAsync(string? adapterId = null)
    {
        if (!CanFind) return;
        var targets = Adapters.Select(a => a.Id)
            .Where(id => StateOf(id) == SessionState.Running && (adapterId is null || id == adapterId)).ToList();
        if (targets.Count == 0) return;
        var find = new FindRun();
        _find = find;
        _report = null;
        var token = find.Cancel.Token;
        try
        {
            RaiseState();
            // 묻는 것을 먼저 끝내야 훑는 도중에 창이 뜨지 않는다
            var approved = new List<string>();
            foreach (var id in targets)
            {
                if (!await ConfirmSearchAsync(id)) continue;
                if (token.IsCancellationRequested || _disposed) return;
                approved.Add(id);
            }
            var subnets = _data.Settings.StaticSubnets.ToArray();
            foreach (var id in approved)
            {
                if (token.IsCancellationRequested || _disposed) break;
                if (StateOf(id) != SessionState.Running) continue;
                find.Adapter = id;
                find.Progress = null;
                find.Searched.Add(id);
                RememberSweep(id, subnets);
                RaiseState();
                var finished = false;
                try
                {
                    finished = await Task.Run(() => _deps.Control.FindStaticAsync(id, subnets, token));
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    Trace.TraceWarning("Device search failed: {0}", e.Message);
                    find.Problems.Add(new(id, MessageKind.Error, ErrorCodes.FindFailed, [e.GetType().Name]));
                }
                // 앞서 온 알림이 화면에 반영된 뒤에 결과를 센다
                await DeliverAsync();
                if (_disposed) return;
                FlushFound();
                // 링크가 끊기면 오류 없이 false가 온다
                if (!finished && !token.IsCancellationRequested
                    && !find.Problems.Any(p => p.AdapterId == id && p.Kind == MessageKind.Error))
                    find.Unfinished.Add(id);
            }
        }
        finally
        {
            if (!_disposed) FlushFound();
            _find = null;
            if (!_disposed)
            {
                if (find.Searched.Count > 0 && IsRunning)
                {
                    var known = Devices.Count(c => c.IsStatic && c.AdapterId is { } id && find.Searched.Contains(id));
                    _report = new(find.Found.Count, known, token.IsCancellationRequested, find.Problems, find.Unfinished,
                        find.Searched.Count > 1);
                }
                RaiseState();
            }
        }
    }

    private async Task<bool> ConfirmSearchAsync(string id)
    {
        if (Row(id) is not { } row) return false;
        if (!_onNetwork.Contains(id) && !IsOnNetwork(row.Info)) return true;
        return Confirm is not null && await Confirm(new ConfirmRequest(L.Get("static_confirm_title"),
            L.Format("confirm_adapter", row.Name) + "\n\n" + L.Get("static_confirm"), L.Get("static_confirm_risk"),
            L.ConfirmContinue, L.Cancel));
    }

    private static bool IsOnNetwork(AdapterInfo info) => info.HasGateway || info.Origin == AddressOrigin.Dhcp;

    private void OnFindProgress(string adapterId, FindProgress progress) => _deps.Post(() =>
    {
        if (_disposed || _find is not { } find || find.Adapter != adapterId || progress.Finished) return;
        // 앞 대역에서 모인 것을 알린다
        FlushFound();
        find.Progress = progress;
        Raise(nameof(FindStatusText));
        Raise(nameof(HasFindStatus));
    });

    // ---- [연결] ----

    public async Task ConnectAsync(DeviceCardViewModel card)
    {
        if (!card.IsStatic || !card.CanConnect || card.Address is not { } target || card.AdapterId is not { } id) return;
        card.ConnectFailure = null;
        if (!int.TryParse(card.ConnectPrefix.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix is < MinConnectPrefix or > MaxConnectPrefix)
        {
            card.ConnectFailure = ("ui.static_prefix_invalid", []);
            card.Refresh();
            return;
        }
        // 그사이 장비가 옮겨 갔거나 주소가 바뀌었거나 지워졌으면 그만둔다
        bool Same() => StateOf(id) == SessionState.Running && Cards.Contains(card) && card.IsStatic
            && card.AdapterId == id && target.Equals(card.Address);

        card.IsConnecting = true;
        card.Refresh();
        if (!_connectGates.TryGetValue(id, out var gate)) _connectGates[id] = gate = new(1, 1);
        await gate.WaitAsync();
        try
        {
            if (_disposed || !Same()) return;
            // 같은 대역의 앞선 [연결]로 이미 닿을 수 있다
            if (Reachable(id, target)) return;
            _connecting[id] = card;
            Remember(_temporary, id);
            var ok = false;
            try
            {
                ok = await Task.Run(() => _deps.Control.ConnectStaticAsync(id, target, prefix));
            }
            catch (Exception e)
            {
                Trace.TraceWarning("Connect failed: {0}", e.Message);
                card.ConnectFailure = (ErrorCodes.ConnectFailed, [e.GetType().Name]);
            }
            await DeliverAsync();
            if (_disposed || !Same()) return;
            if (ok)
            {
                _connected.Add((id, target));
                card.ConnectFailure = null;
            }
            else card.ConnectFailure ??= ("ui.static_connect_failed", []);
        }
        finally
        {
            if (_connecting.GetValueOrDefault(id) == card) _connecting.Remove(id);
            gate.Release();
            card.IsConnecting = false;
            if (!_disposed)
            {
                RaiseState();
                foreach (var other in Devices.Where(c => c.IsStatic && c.AdapterId == id).ToList()) ScanIfReachable(other);
            }
        }
    }

    // ---- 알림과 오류 가로채기 ----

    /// <summary>카드나 찾기 결과에 보일 것이면 가져가고 true.</summary>
    private bool TakeStaticError(string? adapterId, SessionError error)
    {
        if (error.Code == ErrorCodes.TemporaryRemoveFailed && error.Args.Count > 0
            && ParseAddress(error.Args[0]) is { } stuck) _stuck.Add(stuck);
        if (adapterId is null) return false;
        if (ConnectErrors.Contains(error.Code) && _connecting.TryGetValue(adapterId, out var card))
        {
            card.ConnectFailure = (error.Code, error.Args);
            card.Refresh();
            return true;
        }
        if (FindErrors.Contains(error.Code) && _find is { } find && find.Adapter == adapterId)
        {
            find.Problems.Add(new(adapterId, MessageKind.Error, error.Code, error.Args));
            return true;
        }
        return false;
    }

    private bool TakeStaticNotice(string? adapterId, SessionNotice notice)
    {
        if (adapterId is null) return false;
        if (notice.Code is NoticeCodes.FindSkippedOverlap or NoticeCodes.FindSkippedFailed or NoticeCodes.FindAnswersAll
            && _find is { } find && find.Adapter == adapterId)
        {
            find.Problems.Add(new(adapterId, MessageKind.Notice, notice.Code, notice.Args));
            return true;
        }
        // 추가한 주소는 카드에도 보인다
        if (notice.Code == NoticeCodes.StaticAddressAdded && notice.Args.Count > 0
            && notice.Args[0].Split('/') is [var text, var length] && ParseAddress(text) is { } address
            && int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) && prefix is > 0 and <= 32)
        {
            _added.Add((adapterId, address, prefix));
            Remember(_temporary, adapterId).Add(address);
        }
        return false;
    }

    // ---- 상태 변화 ----

    /// <summary>서버를 시작하기 직전.</summary>
    private void RememberAdapter(AdapterItem row)
    {
        _before[row.Id] = row.Info;
        _swept.Remove(row.Id);
        _temporary.Remove(row.Id);
        _stoppedAt.Remove(row.Id);
        if (IsOnNetwork(row.Info)) _onNetwork.Add(row.Id);
        else _onNetwork.Remove(row.Id);
    }

    /// <summary>어댑터의 서버가 동작 상태가 아니게 되었다.</summary>
    private void StaticStopped(string adapterId, SessionState state)
    {
        _connected.RemoveWhere(c => c.Item1 == adapterId);
        _heard.RemoveWhere(h => h.Adapter == adapterId);
        _added.RemoveAll(a => a.Adapter == adapterId);
        Remove(NoticeCodes.StaticAddressAdded, adapterId);
        foreach (var card in Devices.Where(c => c.IsStatic && c.AdapterId == adapterId)) card.ClearConnect();
        Row(adapterId)?.Errors.RemoveAll(e => StaticSideErrors.Contains(e.Code));
        if (state == SessionState.Stopped) _stoppedAt[adapterId] = _deps.Time.GetUtcNow();
        if (IsRunning) return;
        _report = null;
        _find?.Cancel.Cancel();
    }

    // ---- 임시 IP가 대표 주소로 보일 때 ----

    private static List<IPAddress> Remember(Dictionary<string, List<IPAddress>> map, string id)
    {
        if (!map.TryGetValue(id, out var list)) map[id] = list = [];
        return list;
    }

    private void RememberSweep(string id, IReadOnlyList<string> subnets)
    {
        if (Row(id) is { } row) _before.TryAdd(id, row.Info);
        if (!Core.Arp.StaticSubnets.TryParse(subnets, out var networks)) return;
        Remember(_swept, id).AddRange(networks);
    }

    /// <summary>
    /// 대표 주소가 우리가 넣은 임시 IP면 시작하기 전의 주소로 바꿔 본다.
    /// 그래야 화면의 PC IP, 저장하는 설정, 겹침 검사, 고정 IP 판정이 달라지지 않는다.
    /// </summary>
    private AdapterInfo WithoutTemporary(AdapterInfo info)
    {
        if (info.Address is not { } address || !_before.TryGetValue(info.Id, out var before) || address.Equals(before.Address))
            return info;
        var recent = StateOf(info.Id) != SessionState.Stopped
            || (_stoppedAt.TryGetValue(info.Id, out var at) && _deps.Time.GetUtcNow() - at < AddressLag);
        var temporary = _stuck.Contains(address)
            || (recent && ((_temporary.TryGetValue(info.Id, out var added) && added.Contains(address))
                || (_swept.TryGetValue(info.Id, out var swept) && swept.Any(n => Ipv4.SameSubnet(address, n, 24)))));
        return temporary
            ? info with { Address = before.Address, PrefixLength = before.PrefixLength, Origin = before.Origin }
            : info;
    }
}
