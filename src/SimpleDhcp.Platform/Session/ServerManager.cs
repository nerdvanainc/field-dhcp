using System.Globalization;
using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

/// <summary>
/// 어댑터별 <see cref="ServerSession"/>을 묶는다. 권한 프로세스에 하나다(설계 15장).
/// 프로세스 잠금, 남은 복원과 방화벽 정리, 시작 차례, 대역 겹침과 같은 망 검사처럼 어댑터에 걸친 일을 맡는다.
/// Dispose는 모든 어댑터의 중지와 복원을 마친 뒤 끝난다.
/// </summary>
public sealed class ServerManager(SessionDependencies deps) : IServerControl
{
    /// <summary>동시에 켤 수 있는 어댑터 수.</summary>
    public const int MaxAdapters = 16;

    private readonly Lock _gate = new();
    // 시작과 복원 명령은 한 번에 하나씩 차례로 한다
    private readonly SemaphoreSlim _turn = new(1, 1);
    // 아래는 _gate
    private readonly Dictionary<string, ServerSession> _sessions = [];
    private readonly Dictionary<string, SessionState> _states = [];
    private IDisposable? _lock;
    private bool _swept, _disposed;

    internal NetworkProbes Probes { get; } = new();

    private TimeServiceHold? _timeHold;
    /// <summary>어댑터들이 함께 쓰는 시간 서비스 중지.</summary>
    internal TimeServiceHold TimeHold => LazyInitializer.EnsureInitialized(ref _timeHold, () => new TimeServiceHold(
        deps.TimeService, deps.Restore, notice => Raise(null, notice), error => Raise(null, error)));

    public event Action<string, SessionState>? StateChanged;
    public event Action<string, LeaseEvent>? LeaseChanged;
    public event Action<string, DhcpActivity>? Activity;
    public event Action<string, IPAddress>? TimeServed;
    public event Action<string, StaticDevice>? StaticDeviceFound;
    public event Action<string, FindProgress>? FindProgressChanged;
    public event Action<string, TftpDatagram>? TftpRequested;
    public event Action<string?, SessionNotice>? Notice;
    public event Action<string?, SessionError>? Error;

    public IReadOnlyDictionary<string, SessionState> States
    {
        get { lock (_gate) return new Dictionary<string, SessionState>(_states); }
    }

    public SessionState GetState(string adapterId)
    {
        lock (_gate) return _states.GetValueOrDefault(adapterId);
    }

    public async Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default)
    {
        var id = request.AdapterId;
        ServerSession? session = null;
        string? refused = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_sessions.ContainsKey(id)) refused = ErrorCodes.AlreadyRunning;
            else if (_sessions.Count >= MaxAdapters) refused = ErrorCodes.TooManyAdapters;
            else _sessions[id] = session = new ServerSession(this, deps, request, cancel);
        }
        if (session is null)
        {
            Raise(id, new SessionError(refused!,
                refused == ErrorCodes.TooManyAdapters ? [MaxAdapters.ToString(CultureInfo.InvariantCulture)] : []));
            return false;
        }

        // 여기까지 동기이므로 부른 순서가 차례가 된다
        var turn = _turn.WaitAsync(session.CancelToken);
        try
        {
            return await session.StartAsync(async token =>
            {
                await turn.ConfigureAwait(false);
                await PrepareAsync(session, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            // 취소와 차례가 엇갈려 뒤늦게 차례를 받아도 돌려준다
            _ = turn.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) _turn.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>잠금 → 남은 것 정리 → 대역 겹침. 차례를 쥔 채 한다.</summary>
    private async Task PrepareAsync(ServerSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool alone, sweep;
        lock (_gate)
        {
            _lock ??= deps.Restore.TryLock() ?? throw new StartFailure(ErrorCodes.AnotherInstance);
            // 자리를 잡은 것이 없으면 복원 항목은 모두 남은 것이다. 동작 중인 어댑터의 항목은 되돌리면 안 된다
            alone = !_sessions.Values.Any(s => s.ClaimedName is not null);
            sweep = alone && !_swept;
        }

        if (deps.Restore.Exists)
        {
            var (entries, records) = Load();
            // 동작 중인 어댑터의 기록은 남은 것이 아니다
            var stale = alone ? records : records.Where(id => id == session.AdapterId).ToList();
            if (sweep) await SweepAsync(entries, stale).ConfigureAwait(false);
            else if (stale.Count > 0) await CleanLeftoverAsync(stale, stale).ConfigureAwait(false);
            // 앞의 실행이 멈춰 둔 시간 서비스. 시간 서버를 끈 채 시작해도 되돌리며, 실패해도 DHCP는 시작한다
            await TimeHold.RecoverAsync().ConfigureAwait(false);
            SessionError? mine = null;
            foreach (var entry in entries)
            {
                var own = entry.AdapterId == session.AdapterId;
                if (!own && !alone) continue;
                var error = await RestoreEntryAsync(entry, NoticeCodes.RestoredLeftover).ConfigureAwait(false);
                if (error is null) continue;
                if (own) mine = error;
                else
                {
                    // 없어진 어댑터 하나 때문에 다른 어댑터를 막지 않는다
                    Raise(entry.AdapterId, error);
                    Report(entry.AdapterId, SessionState.Faulted);
                }
            }
            if (mine is not null) throw new StartFailure(mine.Code, [.. mine.Args]) { Faulted = true };
        }
        else if (sweep) await SweepAsync([], []).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        Claim(session);
    }

    /// <summary>고른 어댑터끼리 대역이 겹치면 거부하고, 아니면 자리를 잡는다.</summary>
    private void Claim(ServerSession session)
    {
        var name = AdapterName(session.AdapterId);
        var config = session.Config;
        lock (_gate)
        {
            // 잘못된 설정은 세션의 설정 검사가 거부한다
            if (DhcpConfigRules.Validate(config) is null)
            {
                var other = _sessions.Values.FirstOrDefault(s => s != session && s.ClaimedName is not null
                    && Uses(s, config.ServerAddress, config.PrefixLength));
                if (other is not null)
                    throw new StartFailure(ErrorCodes.SubnetOverlap, other.ClaimedName!,
                        $"{other.Config.ServerAddress}/{other.Config.PrefixLength.ToString(CultureInfo.InvariantCulture)}");
            }
            session.ClaimedName = name;
        }
    }

    private string AdapterName(string id)
    {
        try
        {
            return deps.Adapters.GetAdapters().FirstOrDefault(a => a.Id == id)?.Name ?? id;
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot list adapters: {0}", e.Message);
            return id;
        }
    }

    private (IReadOnlyList<SavedAddress> Entries, IReadOnlyList<string> Firewall) Load()
    {
        try
        {
            return (deps.Restore.Load(), deps.Restore.FirewallAdapters);
        }
        catch (Exception e)
        {
            throw new StartFailure(ErrorCodes.RestoreFileInvalid, ErrorText.Reason(e), deps.Restore.FilePath) { Faulted = true };
        }
    }

    /// <summary>항목 하나를 되돌리고 지운다. 성공하면 알리고 null, 실패하면 항목을 남기고 오류를 돌려준다.</summary>
    private async Task<SessionError?> RestoreEntryAsync(SavedAddress entry, string notice)
    {
        try
        {
            await deps.Addresses.RestoreAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return new(ErrorCodes.RestoreFailed, [ErrorText.Reason(e)]);
        }
        try
        {
            deps.Restore.Delete(entry.AdapterId);
        }
        catch (Exception e)
        {
            return new(ErrorCodes.RestoreFileDeleteFailed, [ErrorText.Reason(e)]);
        }
        Raise(entry.AdapterId, new SessionNotice(notice, [entry.AdapterName]));
        Resolved(entry.AdapterId);
        return null;
    }

    /// <summary>
    /// 남은 것을 되돌린 어댑터는 Stopped다. 화면이 앞의 권한 프로세스에서 문제 상태를 받았을 수 있어
    /// 여기서 몰랐던 어댑터도 알린다. 시작 중인 어댑터의 상태는 그 세션이 알린다.
    /// </summary>
    private void Resolved(string adapterId)
    {
        lock (_gate)
        {
            if (_sessions.ContainsKey(adapterId)) return;
            _states.Remove(adapterId);
        }
        Invoke(() => StateChanged?.Invoke(adapterId, SessionState.Stopped));
    }

    /// <summary>지울 규칙의 어댑터. netsh는 와일드카드 삭제가 없어 복원 항목과 현재 어댑터로 만든다.</summary>
    private List<string> RuleOwners(IReadOnlyList<SavedAddress> entries)
    {
        var ids = entries.Select(e => e.AdapterId).ToList();
        try
        {
            ids.AddRange(deps.Adapters.GetAdapters().Select(a => a.Id));
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot list adapters: {0}", e.Message);
        }
        return ids;
    }

    /// <summary>강제 종료로 남은 규칙 정리. 실패해도 시작은 한다(규칙은 추가하기 전에 다시 지운다).</summary>
    private Task SweepAsync(IReadOnlyList<SavedAddress> entries, IReadOnlyList<string> records)
    {
        // 차례를 쥔 채 부르므로 겹치지 않는다
        _swept = true;
        return CleanLeftoverAsync(RuleOwners(entries).Concat(records), records);
    }

    /// <summary>지운 것이 확인되면 기록을 뺀다. 실패하면 남겨 다음에 다시 한다.</summary>
    private async Task CleanLeftoverAsync(IEnumerable<string> owners, IReadOnlyList<string> records)
    {
        try
        {
            await deps.Firewall.CleanAsync(owners.Distinct().ToList(), CancellationToken.None).ConfigureAwait(false);
            foreach (var id in records) deps.Restore.SetFirewallAdapter(id, false);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot remove leftover firewall rules: {0}", e.Message);
        }
    }

    public async Task StopAsync(string? adapterId = null, CancellationToken cancel = default)
    {
        ServerSession[] targets;
        lock (_gate)
            targets = adapterId is null ? [.. _sessions.Values]
                : _sessions.TryGetValue(adapterId, out var one) ? [one] : [];
        // 모두 취소를 먼저 걸어야 차례를 기다리던 시작이 이어지지 않는다
        foreach (var session in targets) session.Cancel();
        // 한 어댑터의 되돌리기가 느려도 나머지를 함께 되돌린다
        await Task.WhenAll(targets.Select(s => Task.Run(s.StopAsync))).WaitAsync(cancel).ConfigureAwait(false);
    }

    public Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations, CancellationToken cancel = default)
    {
        ServerSession[] targets;
        lock (_gate) targets = [.. _sessions.Values];
        var ok = true;
        foreach (var session in targets) ok &= session.SetReservations(reservations);
        return Task.FromResult(ok);
    }

    public Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
    {
        if (Static(adapterId) is { } work) return work.FindAsync(subnets, cancel);
        Raise(adapterId, new SessionError(ErrorCodes.StaticNotRunning, []));
        return Task.FromResult(false);
    }

    public Task CancelFindAsync(string adapterId, CancellationToken cancel = default)
    {
        Static(adapterId)?.CancelFind();
        return Task.CompletedTask;
    }

    public Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
    {
        if (Static(adapterId) is { } work) return work.ConnectAsync(device, prefix, cancel);
        Raise(adapterId, new SessionError(ErrorCodes.StaticNotRunning, []));
        return Task.FromResult(false);
    }

    private StaticWork? Static(string adapterId)
    {
        lock (_gate) return _sessions.GetValueOrDefault(adapterId)?.Static;
    }

    /// <summary>
    /// 임시 IP를 넣을 대역을 잡는다. 다른 어댑터의 주소나 다른 서버의 대역과 겹치면 그 어댑터 이름을 돌려준다.
    /// 확인과 예약을 함께 해 두 어댑터가 같은 대역을 잡지 않게 한다.
    /// </summary>
    internal string? ReserveSubnet(ServerSession session, IPAddress address, int prefix, IReadOnlyList<PcSubnet> others)
    {
        lock (_gate)
        {
            var server = _sessions.Values.FirstOrDefault(s => s != session && s.ClaimedName is not null
                && Uses(s, address, prefix));
            var name = server?.ClaimedName ?? others.FirstOrDefault(o => o.PrefixLength is > 0 and <= 32
                && Ipv4.Overlaps(address, prefix, o.Address, o.PrefixLength))?.Name;
            if (name is null) session.TemporarySubnets.Add((address, prefix));
            return name;
        }
    }

    internal void ReleaseSubnet(ServerSession session, IPAddress address, int prefix)
    {
        lock (_gate) session.TemporarySubnets.Remove((address, prefix));
    }

    private static bool Uses(ServerSession session, IPAddress address, int prefix)
        => Ipv4.Overlaps(address, prefix, session.Config.ServerAddress, session.Config.PrefixLength)
           || session.TemporarySubnets.Any(t => Ipv4.Overlaps(address, prefix, t.Address, t.Prefix));

    public async Task<bool> RestoreAsync(CancellationToken cancel = default)
    {
        bool busy;
        lock (_gate)
        {
            if (_disposed) return false;
            busy = _sessions.Count > 0;
        }
        if (busy) return Refuse(ErrorCodes.AlreadyRunning);
        await _turn.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            lock (_gate) busy = _sessions.Count > 0;
            if (busy) return Refuse(ErrorCodes.AlreadyRunning);
            using var held = deps.Restore.TryLock();
            if (held is null) return Refuse(ErrorCodes.AnotherInstance);
            return await RestoreAllAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse(ErrorCodes.RestoreFailed, ErrorText.Reason(e));
        }
        finally
        {
            _turn.Release();
        }
    }

    private bool Refuse(string code, params string[] args)
    {
        Raise(null, new SessionError(code, args));
        return false;
    }

    /// <summary>남은 항목과 방화벽 규칙을 모두 되돌린다. 하나가 실패해도 나머지를 계속한다.</summary>
    private async Task<bool> RestoreAllAsync()
    {
        var clean = true;
        IReadOnlyList<SavedAddress> entries = [];
        IReadOnlyList<string> records = [];
        var failed = new HashSet<string>();
        var readable = true;
        try
        {
            var timeStopped = false;
            if (deps.Restore.Exists)
            {
                (entries, records) = Load();
                timeStopped = deps.Restore.TimeServiceStopped;
            }
            if (entries.Count == 0 && !timeStopped && records.Count == 0) Raise(null, new SessionNotice(NoticeCodes.NothingToRestore, []));
        }
        catch (StartFailure e)
        {
            Raise(null, e.Error);
            readable = clean = false;
        }

        foreach (var entry in entries)
        {
            if (await RestoreEntryAsync(entry, NoticeCodes.Restored).ConfigureAwait(false) is not { } error) continue;
            Raise(entry.AdapterId, error);
            Report(entry.AdapterId, SessionState.Faulted);
            failed.Add(entry.AdapterId);
            clean = false;
        }

        var timeRestored = await TimeHold.RecoverAsync().ConfigureAwait(false);
        clean &= timeRestored;

        string[] faulted;
        lock (_gate) faulted = _states.Where(p => p.Value == SessionState.Faulted).Select(p => p.Key).ToArray();
        try
        {
            var owners = RuleOwners(entries).Concat(records).Concat(faulted).Distinct().ToList();
            await deps.Firewall.CleanAsync(owners, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Raise(null, new SessionError(ErrorCodes.FirewallCloseFailed, [ErrorText.Reason(e)]));
            return false;
        }
        try
        {
            foreach (var id in records) deps.Restore.SetFirewallAdapter(id, false);
        }
        catch (Exception e)
        {
            Raise(null, new SessionError(ErrorCodes.RestoreFileDeleteFailed, [ErrorText.Reason(e)]));
            return false;
        }
        // 주소 항목이 없던 어댑터는 여기서 알린다
        var ruleOnly = records.Where(id => entries.All(e => e.AdapterId != id)).ToList();
        if (ruleOnly.Count > 0) Raise(null, new SessionNotice(NoticeCodes.RestoredFirewall, []));
        foreach (var id in ruleOnly) Resolved(id);
        // 항목이 남지 않은 어댑터는 더 되돌릴 것이 없다
        if (readable && timeRestored)
            foreach (var id in faulted.Where(id => !failed.Contains(id))) Report(id, SessionState.Stopped);
        return clean;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
        // 복원 명령이 돌고 있으면 끝날 때까지 기다린다
        await _turn.WaitAsync().ConfigureAwait(false);
        _turn.Release();
        deps.Adapters.Dispose();
    }

    /// <summary>세션이 되돌리기를 마쳤다. 마지막이면 프로세스 잠금을 놓는다.</summary>
    internal void Ending(ServerSession session)
    {
        lock (_gate)
        {
            if (_sessions.GetValueOrDefault(session.AdapterId) != session) return;
            _sessions.Remove(session.AdapterId);
            if (_sessions.Count > 0) return;
            _lock?.Dispose();
            _lock = null;
        }
    }

    /// <summary>같은 어댑터의 새 세션이 이미 있으면 끝난 세션의 상태는 버린다.</summary>
    internal void Report(ServerSession session, SessionState state)
    {
        lock (_gate)
            if (_sessions.GetValueOrDefault(session.AdapterId) is { } current && current != session) return;
        Report(session.AdapterId, state);
    }

    private void Report(string adapterId, SessionState state)
    {
        lock (_gate)
        {
            if (_states.GetValueOrDefault(adapterId) == state) return;
            if (state == SessionState.Stopped) _states.Remove(adapterId);
            else _states[adapterId] = state;
        }
        Invoke(() => StateChanged?.Invoke(adapterId, state));
    }

    internal void Raise(string adapterId, LeaseEvent e) => Invoke(() => LeaseChanged?.Invoke(adapterId, e));

    internal void Raise(string adapterId, DhcpActivity activity) => Invoke(() => Activity?.Invoke(adapterId, activity));

    internal void Raise(string adapterId, IPAddress device) => Invoke(() => TimeServed?.Invoke(adapterId, device));

    internal void Raise(string adapterId, StaticDevice device) => Invoke(() => StaticDeviceFound?.Invoke(adapterId, device));

    internal void Raise(string adapterId, FindProgress progress) => Invoke(() => FindProgressChanged?.Invoke(adapterId, progress));
    internal void Raise(string adapterId, TftpDatagram request) => Invoke(() => TftpRequested?.Invoke(adapterId, request));

    internal void Raise(string? adapterId, SessionNotice notice) => Invoke(() => Notice?.Invoke(adapterId, notice));

    internal void Raise(string? adapterId, SessionError error) => Invoke(() => Error?.Invoke(adapterId, error));

    /// <summary>구독자의 예외가 되돌리기나 수신을 끊지 않게 한다.</summary>
    private static void Invoke(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceError("Event handler failed: {0}", e);
        }
    }
}
