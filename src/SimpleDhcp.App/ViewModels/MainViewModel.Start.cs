using System.Diagnostics;
using System.Globalization;
using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>시작, 다시 시도, 중지. 고른 어댑터를 하나씩 차례로 시작한다.</summary>
public sealed partial class MainViewModel
{
    private static readonly string[] LaunchErrors =
    [
        ErrorCodes.PkexecMissing, ErrorCodes.HelperLaunchFailed, ErrorCodes.HelperTimeout,
        ErrorCodes.HelperExited, ErrorCodes.HelperPeerRejected, ErrorCodes.ProtocolError,
    ];

    /// <summary>시작을 기다리는 어댑터.</summary>
    private readonly List<string> _queue = [];
    /// <summary>시작을 요청한 어댑터별 설정.</summary>
    private readonly Dictionary<string, DhcpServerConfig> _configs = [];
    private string? _startingId;
    /// <summary>차례로 시작하는 중.</summary>
    private bool _starting;
    private bool _stopRequested;
    /// <summary>권한 프로세스를 쓸 수 없다. 남은 어댑터로 다시 묻지 않는다.</summary>
    private volatile bool _launchFailed;

    public async Task StartAsync()
    {
        if (!CanStart) return;
        var rows = CheckedRows.ToList();
        // 뽑힌 어댑터에 남겨 둔 실패 이유는 새로 시작하면 버린다
        _parted.Clear();
        // 시간 서비스를 되돌리지 못했다는 안내는 다시 시작했다는 알림이 올 때까지 남긴다
        foreach (var message in Messages.Where(m => m.Code != ErrorCodes.TimeServiceStartFailed).ToList())
            Messages.Remove(message);
        foreach (var row in Adapters) row.Errors.Clear();

        // 입력에 문제가 있으면 아무것도 시작하지 않는다
        var configs = new List<DhcpServerConfig>();
        var earlier = new List<AdapterItem>();
        var valid = true;
        foreach (var row in rows)
        {
            if (Check(row, earlier) is { } config) configs.Add(config);
            else valid = false;
            earlier.Add(row);
        }
        if (!valid)
        {
            RaiseState();
            return;
        }
        var skipped = _data.Reservations.Count - configs.SelectMany(c => UsableReservations(c).Keys).Distinct().Count();
        if (skipped > 0) Add(AppMessage(null, "app.reservations-skipped", skipped.ToString(CultureInfo.InvariantCulture)));

        _startedIds = rows.Select(r => r.Id).ToList();
        _startedWith = Snapshot();
        _queue.AddRange(_startedIds);
        await RunQueueAsync();
    }

    internal bool CanRetry(AdapterItem row)
        => row.Checked && row.HasError && !row.Missing && !IsRowActive(row.Id) && !_restoring
           && !(_starting && _stopRequested);

    /// <summary>실패한 어댑터 하나를 다시 시작한다. 다른 어댑터가 동작 중이어도 된다.</summary>
    public async Task RetryAsync(AdapterItem row)
    {
        if (!CanRetry(row)) return;
        ClearRowErrors(row);
        if (!IsActive)
        {
            _startedIds = CheckedRows.Select(r => r.Id).ToList();
            _startedWith = Snapshot();
        }
        _queue.Add(row.Id);
        if (_starting) RaiseState();
        else await RunQueueAsync();
    }

    private async Task RunQueueAsync()
    {
        _starting = true;
        _stopRequested = false;
        _launchFailed = false;
        RaiseState();
        try
        {
            while (_queue.Count > 0 && !_stopRequested && !_launchFailed && !_disposed)
            {
                var id = _queue[0];
                _queue.RemoveAt(0);
                if (Row(id) is not { } row) continue;
                _startingId = id;
                RaiseState();
                await StartOneAsync(row);
                await DeliverAsync();
                _startingId = null;
            }
        }
        finally
        {
            _queue.Clear();
            _startingId = null;
            _starting = false;
            if (!_disposed)
            {
                RaiseState();
                if (!IsActive) await RefreshAdaptersAsync();
            }
        }
    }

    /// <summary>
    /// 앞서 보낸 상태 알림이 화면에 반영될 때까지 기다린다. 다음 어댑터의 대역 검사와 동작 여부가 그것에 달려 있다.
    /// </summary>
    private Task DeliverAsync()
    {
        var done = new TaskCompletionSource();
        _deps.Post(done.SetResult);
        return done.Task;
    }

    private async Task StartOneAsync(AdapterItem row)
    {
        var id = row.Id;
        // 차례를 기다리는 동안 다른 어댑터가 달라졌을 수 있다
        if (Check(row, []) is not { } config) return;
        SaveRow(row, config);
        RememberAdapter(row);
        _configs[id] = config;
        var request = new SessionRequest(id, config, KnownLeases());
        var tftp = (_data.Settings.TftpFolder, _data.Settings.TftpAllowWrite);
        var folderProblem = _data.Settings.Tftp && !config.Tftp ? TftpFolderProblem() : null;
        while (true)
        {
            // 69번이 열리면 곧바로 요청이 올 수 있어 시작하기 전에 준비한다
            if (config.Tftp) Tftp.Prepare(id, config.ServerAddress, tftp.TftpFolder, tftp.TftpAllowWrite, request.KnownLeases);
            var (ok, errors) = await AttemptAsync(request);
            if (_disposed) return;
            if (ok && _stopRequested)
            {
                // 중지가 시작보다 먼저 처리되면 서버가 켜진 채 남는다
                await StopAsync();
                return;
            }
            var ask = ok || _stopRequested ? null : errors.FirstOrDefault(e =>
                (e.Error.Code == ErrorCodes.ConnectedNetwork && !request.AllowConnectedNetwork)
                || (e.Error.Code == ErrorCodes.Unverified && !request.AllowUnverified)).Error;
            if (ask is null)
            {
                // 동작 상태 알림이 먼저 반영되어야 그때 줄의 오류를 지워도 여기서 보이는 이유가 남는다
                await DeliverAsync();
                if (_disposed) return;
                foreach (var (from, error) in errors)
                    if (!(_stopRequested && error.Code is ErrorCodes.ConnectedNetwork or ErrorCodes.Unverified))
                        ShowError(from, error, alert: false);
                if (ok && folderProblem is not null)
                    ShowError(id, new SessionError(ErrorCodes.TftpFolderInvalid, [folderProblem]), alert: false);
                return;
            }
            var confirmed = await AskAsync(row, ask);
            if (_stopRequested || _disposed) return;
            if (!confirmed)
            {
                // 여러 개를 켤 때는 어느 것이 빠졌는지와 다시 시도할 길을 남긴다
                if (CheckedRows.Count() > 1) Fail(row, AppMessage(id, "ui.start_declined"));
                return;
            }
            if (ask.Code == ErrorCodes.ConnectedNetwork) _onNetwork.Add(id);
            request = ask.Code == ErrorCodes.ConnectedNetwork
                ? request with { AllowConnectedNetwork = true }
                : request with { AllowUnverified = true };
        }
    }

    private async Task<(bool Ok, List<(string? Adapter, SessionError Error)> Errors)> AttemptAsync(SessionRequest request)
    {
        var errors = new List<(string?, SessionError)>();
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
            lock (_errorGate) errors.Add((request.AdapterId, new SessionError(ErrorCodes.StartFailed, [e.GetType().Name])));
            return (false, errors);
        }
        finally
        {
            lock (_errorGate) _collect = null;
        }
    }

    private Task<bool> AskAsync(AdapterItem row, SessionError error)
    {
        if (Confirm is null) return Task.FromResult(false);
        var connected = error.Code == ErrorCodes.ConnectedNetwork;
        // 링크가 없으면 검사할 수 없었던 까닭을 화면의 언어로 알린다
        var reason = !row.Info.IsUp ? L.Get("confirm_unverified_nolink")
            : error.Args.Count > 0 ? "(" + error.Args[0] + ")" : "";
        var message = connected ? L.ConfirmConnected : L.Format("confirm_unverified", reason);
        return Confirm(new ConfirmRequest(L.ConfirmTitle, L.Format("confirm_adapter", row.Name) + "\n\n" + message,
            connected ? L.ConfirmConnectedRisk : L.ConfirmUnverifiedRisk, L.ConfirmContinue, L.Cancel));
    }

    public async Task StopAsync()
    {
        _stopRequested = true;
        _queue.Clear();
        _find?.Cancel.Cancel();
        RaiseState();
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

    /// <summary>
    /// 줄의 입력을 검사해 설정을 만든다. 문제가 있으면 그 줄에 이유를 남기고 null.
    /// </summary>
    /// <param name="earlier">함께 시작할 어댑터 가운데 먼저 검사한 것.</param>
    private DhcpServerConfig? Check(AdapterItem row, IReadOnlyList<AdapterItem> earlier)
    {
        if (ServerSetting(row) is not { } server)
        {
            Fail(row, AppMessage(row.Id, "app.address-invalid"));
            return null;
        }
        var config = BuildConfig(row.Id, server.Address, server.Prefix, out var note);
        if (DhcpConfigRules.Validate(config) is { } invalid)
        {
            Fail(row, new MessageViewModel(MessageKind.Error, ErrorCodes.ConfigInvalid, [invalid], L, row.Id));
            return null;
        }
        // 함께 켤 어댑터, 이미 켠 어댑터, PC의 다른 어댑터와 겹치면 안 된다
        var others = Adapters.Where(a => a != row && (earlier.Contains(a) || IsRowRunningOrStarting(a.Id)))
            .Select(a => (Row: a, Setting: _configs.TryGetValue(a.Id, out var running) && IsRowRunningOrStarting(a.Id)
                ? (running.ServerAddress, running.PrefixLength) : ServerSetting(a)))
            .Where(o => o.Setting is not null)
            .Select(o => (o.Row, o.Setting!.Value.Item1, o.Setting.Value.Item2))
            // 연결되지 않은 어댑터는 통신을 방해하지 않는다
            .Concat(OtherPcSubnets(row).Where(o => o.Row.Info.IsUp));
        foreach (var (other, address, prefix) in others)
        {
            if (!Ipv4.Overlaps(server.Address, server.Prefix, address, prefix)) continue;
            Fail(row, new MessageViewModel(MessageKind.Error, ErrorCodes.SubnetOverlap,
                [other.Name, $"{address}/{prefix.ToString(CultureInfo.InvariantCulture)}"], L, row.Id));
            return null;
        }
        if (note is not null) Add(note);
        return config;
    }

    private DhcpServerConfig BuildConfig(string id, IPAddress server, int prefix, out MessageViewModel? note)
    {
        note = null;
        var settings = _data.Settings;
        var config = DhcpConfigRules.CreateDefault(server, prefix) with
        {
            LeaseTime = TimeSpan.FromMinutes(settings.LeaseMinutes),
            SendGateway = settings.SendGateway,
            TimeServer = settings.TimeServer,
            Tftp = settings.Tftp && TftpFolderProblem() is null,
            DnsServers = settings.Dns.Select(ParseAddress).OfType<IPAddress>().Take(8).ToList(),
        };
        // 부팅 파일은 TFTP로 내주므로 TFTP를 켤 때만 알린다
        if (config.Tftp && settings.BootFile.Length > 0) config = config with { BootFile = settings.BootFile };
        if (DhcpConfigRules.Validate(config) is not null) return config;
        var saved = SavedSettings(id);
        if (saved.PoolFirst.Length > 0 || saved.PoolLast.Length > 0)
        {
            var pool = ParseAddress(saved.PoolFirst) is { } first && ParseAddress(saved.PoolLast) is { } last
                ? config with { PoolFirst = first, PoolLast = last } : null;
            if (pool is not null && DhcpConfigRules.Validate(pool) is null) config = pool;
            else note = AppMessage(id, "app.pool-fallback");
        }
        return config with { Reservations = UsableReservations(config) };
    }

    private void SaveRow(AdapterItem row, DhcpServerConfig config)
    {
        var settings = _data.Settings;
        var entry = SavedSettings(row.Id);
        entry.Address = config.ServerAddress.ToString();
        entry.PrefixLength = config.PrefixLength;
        var first = row == CheckedRows.FirstOrDefault();
        settings.Upsert(entry);
        // 처음 실행의 기본 선택은 시작할 때 기억한다
        if (_wanted.Count == 0)
        {
            _wanted = CheckedRows.Select(a => a.Id).ToList();
            settings.SelectedAdapters = [.. _wanted];
        }
        if (first)
        {
            settings.AdapterId = row.Id;
            settings.ServerAddress = entry.Address;
            settings.PrefixLength = entry.PrefixLength;
        }
        Changed();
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
}
