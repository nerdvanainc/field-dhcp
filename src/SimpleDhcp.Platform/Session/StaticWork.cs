using System.Globalization;
using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Arp;

namespace SimpleDhcp.Platform;

/// <summary>
/// 동작 중인 서버 하나의 고정 IP 장비 찾기(설계 9장): 듣기, 대역 훑기, [연결].
/// 임시 IP는 추가하기 전에 복원 파일에 적고 지운 뒤에 뺀다. 서버가 끝날 때 <see cref="CloseAsync"/>로
/// 모든 일을 그치게 하면, 남은 주소는 <see cref="Entry"/>를 되돌려 지운다.
/// </summary>
internal sealed class StaticWork
{
    private const int MaxReported = 256, MaxObserved = 1024, MaxConnected = 8, Candidates = 10, SweepThreads = 128;
    private const int SweepPrefix = 24, MinPrefix = 16, MaxPrefix = 30;
    /// <summary>한 대역에서 이만큼의 주소로 답하는 MAC은 장비가 아니라 대신 답하는 것(proxy ARP)으로 본다.</summary>
    private const int AnswersAllCount = 8;
    private const string UnknownSubnets = "Cannot read the PC's addresses";
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(5);
    /// <summary>IP를 준 직후 이 시간 동안은 다른 IP로 온 ARP를 옛것으로 본다.</summary>
    private static readonly TimeSpan GrantLag = TimeSpan.FromSeconds(10);

    private readonly ServerManager _host;
    private readonly SessionDependencies _deps;
    private readonly ServerSession _session;
    private readonly Func<IReadOnlyList<Lease>> _leases;
    private readonly IPAddress _server;
    private readonly int _serverPrefix;
    private readonly AdapterInfo _adapter;
    /// <summary>서버가 시작하면서 만든 복원 항목. 없었으면 임시 IP가 모두 빠질 때 항목도 지운다.</summary>
    private readonly bool _hadEntry;
    /// <summary>서버 주소를 우리가 넣었는지. 아니면 원래 연결은 되돌릴 대상이 아니다.</summary>
    private readonly bool _owned;

    // 복원 항목과 주소를 바꾸는 일은 하나씩 한다
    private readonly SemaphoreSlim _addresses = new(1, 1);
    private readonly SemaphoreSlim _connect = new(1, 1);
    private SavedAddress? _entry; // _addresses

    private readonly Lock _gate = new();
    // 아래는 _gate
    private readonly CancellationTokenSource _close = new();
    private readonly List<Task> _jobs = [];
    private bool _closed;
    private CancellationTokenSource? _find;
    private readonly Dictionary<IPAddress, int> _connected = [];
    private IPAddress? _sweepAddress;
    private readonly HashSet<(MacAddress, IPAddress)> _reported = [];
    private bool _limitTold;
    /// <summary>훑는 중인 대역. 그 대역의 것은 다 훑은 뒤에 함께 가려낸다.</summary>
    private Sweep? _sweeping;
    /// <summary>찾기 한 번 동안 알린 것. 찾는 중이 아니면 null.</summary>
    private HashSet<(MacAddress, IPAddress)>? _toldInFind;
    private readonly HashSet<(MacAddress, uint Network)> _answersAll = [];
    /// <summary>들은 장비의 주소. 임시 IP로 고르지 않는다.</summary>
    private readonly HashSet<IPAddress> _observed = [];
    private PcState? _pc;

    private CancellationTokenSource? _listenCancel;
    private Task? _listener;
    private int _listenIndex;
    private bool _reapplyTold;

    private sealed class Sweep(uint network)
    {
        public uint Network => network;
        /// <summary>물음에 답한 것과, 그동안 듣기에 들린 것.</summary>
        public HashSet<(MacAddress Mac, IPAddress Address)> Answered { get; } = [];
        public HashSet<(MacAddress Mac, IPAddress Address)> Heard { get; } = [];
    }

    /// <param name="Known">PC의 대역을 모두 읽었다. 아니면 겹치는지 알 수 없다.</param>
    private sealed record PcState(HashSet<MacAddress> Macs, IReadOnlyList<PcSubnet> Subnets, bool Known, long At);

    public StaticWork(ServerManager host, SessionDependencies deps, ServerSession session, AdapterInfo adapter,
        SavedAddress? entry, bool owned, Func<IReadOnlyList<Lease>> leases)
    {
        _host = host;
        _deps = deps;
        _session = session;
        _adapter = adapter;
        _entry = entry;
        _hadEntry = entry is not null;
        _owned = owned;
        _leases = leases;
        _server = session.Config.ServerAddress;
        _serverPrefix = session.Config.PrefixLength;
    }

    private string Id => _session.AdapterId;

    /// <summary>되돌릴 것. <see cref="CloseAsync"/>가 끝난 뒤에 읽는다.</summary>
    public SavedAddress? Entry => _entry;

    // ---- 끝내기 ----

    /// <summary>모든 일에 취소를 건다. 기다리지 않는다.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _ = _close.CancelAsync();
        }
    }

    /// <summary>듣기, 훑기, 연결이 모두 끝날 때까지 기다린다. 훑기는 자기 임시 IP를 지우고 끝난다.</summary>
    public async Task CloseAsync()
    {
        Cancel();
        Task[] jobs;
        lock (_gate) jobs = [.. _jobs];
        await Task.WhenAll(jobs).ConfigureAwait(false);
        await StopListenerAsync().ConfigureAwait(false);
    }

    /// <summary>끝내는 중이면 null. 돌려준 것은 일이 끝나면 완료한다.</summary>
    private TaskCompletionSource? Join()
    {
        lock (_gate)
        {
            if (_closed) return null;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _jobs.RemoveAll(t => t.IsCompleted);
            _jobs.Add(done.Task);
            return done;
        }
    }

    // ---- 감시 ----

    public void LinkLost()
    {
        lock (_gate) _ = _find?.CancelAsync();
    }

    /// <summary>링크가 있을 때 부른다. 사라진 [연결] 주소를 다시 넣고, 인터페이스가 바뀌었으면 듣기를 다시 연다.</summary>
    public async Task ReconcileAsync(AdapterInfo adapter, CancellationToken token)
    {
        KeyValuePair<IPAddress, int>[] connected;
        lock (_gate)
        {
            _pc = null;
            connected = [.. _connected];
        }
        foreach (var (address, prefix) in connected)
        {
            if (adapter.HasAddress(address)) continue;
            await _addresses.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // 그사이 지운 것은 다시 넣지 않는다
                lock (_gate)
                    if (!_connected.ContainsKey(address)) continue;
                await _deps.Addresses.AddTemporaryAsync(adapter, address, prefix, token).ConfigureAwait(false);
                _reapplyTold = false;
            }
            catch (AddressAlreadyPresentException)
            {
                // 목록이 늦게 바뀐 것이다
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (!_reapplyTold) Tell(NoticeCodes.AddressReapplyFailed, ErrorText.Reason(e));
                _reapplyTold = true;
            }
            finally
            {
                _addresses.Release();
            }
        }
        if (_listener is null || adapter.Index == _listenIndex) return;
        await StopListenerAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        StartListener(adapter);
    }

    // ---- 듣기 ----

    public void StartListener(AdapterInfo adapter)
    {
        CancellationTokenSource cancel;
        lock (_gate)
        {
            if (_closed) return;
            cancel = CancellationTokenSource.CreateLinkedTokenSource(_close.Token);
        }
        _listenIndex = adapter.Index;
        _listenCancel = cancel;
        _listener = Task.Run(() => ListenAsync(adapter, cancel.Token));
    }

    private async Task ListenAsync(AdapterInfo adapter, CancellationToken token)
    {
        try
        {
            var listener = _deps.CreateArpListener(adapter);
            await using var _ = listener.ConfigureAwait(false);
            await foreach (var frame in listener.ReceiveAsync(token).ConfigureAwait(false))
            {
                if (ArpPacket.TryParse(frame, out var packet) && packet!.TryGetDevice(out var mac, out var address, out var probe))
                    Consider(mac, address, probe);
            }
            if (!token.IsCancellationRequested) Fail(ErrorCodes.ListenFailed, "Capture ended");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            // 듣기 없이도 DHCP와 훑기는 동작한다
            Fail(ErrorCodes.ListenFailed, ErrorText.Reason(e));
        }
    }

    private async Task StopListenerAsync()
    {
        var (cancel, listener) = (_listenCancel, _listener);
        (_listenCancel, _listener) = (null, null);
        if (cancel is not null) await cancel.CancelAsync().ConfigureAwait(false);
        if (listener is not null) await listener.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancel?.Dispose();
    }

    /// <summary>듣기와 훑기가 함께 쓰는 거르기. 고정 IP 장비면 알리거나, 훑는 대역의 것은 모은다.</summary>
    /// <param name="answered">훑기의 물음에 대한 답이다.</param>
    private void Consider(MacAddress mac, IPAddress address, bool probe, bool answered = false)
    {
        // 듣기는 한 번만 알리므로 이미 알린 것은 더 볼 것이 없다
        if (!answered)
            lock (_gate)
                if (_reported.Contains((mac, address))) return;
        var pc = Pc();
        if (pc.Macs.Contains(mac)) return;
        if (probe)
        {
            // PC의 IP를 묻기만 한 것
            if (address.Equals(_server) || pc.Subnets.Any(s => s.Address.Equals(address))) return;
        }
        else
        {
            lock (_gate)
                if (_observed.Count < MaxObserved) _observed.Add(address);
        }
        if (_leases().FirstOrDefault(l => l.Mac == mac) is { } lease && UsesLease(lease, address, probe)) return;

        var network = NetworkOf(address);
        lock (_gate)
        {
            if (answered)
            {
                _sweeping?.Answered.Add((mac, address));
                return;
            }
            if (_answersAll.Contains((mac, network))) return;
            if (_sweeping is { } sweep && sweep.Network == network)
            {
                if (sweep.Heard.Count < MaxObserved) sweep.Heard.Add((mac, address));
                return;
            }
        }
        Report(mac, address, again: false);
    }

    private static uint NetworkOf(IPAddress address) => Ipv4.ToUInt(address) & Ipv4.Mask(SweepPrefix);

    /// <param name="again">이미 알린 것도 이번 찾기에서 아직이면 다시 알린다. 상한은 새로 쓰지 않는다.</param>
    private void Report(MacAddress mac, IPAddress address, bool again)
    {
        var full = false;
        lock (_gate)
        {
            var key = (mac, address);
            if (_reported.Contains(key))
            {
                if (!again || _toldInFind?.Add(key) != true) return;
            }
            else if (_reported.Count >= MaxReported)
            {
                if (_limitTold) return;
                _limitTold = full = true;
            }
            else
            {
                _reported.Add(key);
                _toldInFind?.Add(key);
            }
        }
        if (full) Tell(NoticeCodes.StaticDeviceLimit, MaxReported.ToString(CultureInfo.InvariantCulture));
        else _host.Raise(Id, new StaticDevice(mac, address));
    }

    /// <summary>대역 하나에서 모은 것을 알린다. 여러 주소로 답한 MAC은 빼고 한 번만 알려 준다.</summary>
    /// <param name="completed">다 훑었다. 아니면 앞서 가려낸 것을 그대로 둔다.</param>
    private void Flush(Sweep sweep, string label, bool completed)
    {
        MacAddress[] proxies;
        (MacAddress Mac, IPAddress Address)[] answered, heard;
        lock (_gate)
        {
            _sweeping = null;
            proxies = sweep.Answered.GroupBy(a => a.Mac).Where(g => g.Count() >= AnswersAllCount).Select(g => g.Key).ToArray();
            if (completed) _answersAll.RemoveWhere(a => a.Network == sweep.Network);
            foreach (var mac in proxies) _answersAll.Add((mac, sweep.Network));
            (MacAddress, IPAddress)[] Devices(HashSet<(MacAddress Mac, IPAddress Address)> found)
                => [.. found.Where(f => !_answersAll.Contains((f.Mac, sweep.Network))).OrderBy(f => Ipv4.ToUInt(f.Address))];
            answered = Devices(sweep.Answered);
            heard = Devices(sweep.Heard);
        }
        foreach (var (mac, address) in answered) Report(mac, address, again: true);
        foreach (var (mac, address) in heard) Report(mac, address, again: false);
        foreach (var mac in proxies) Tell(NoticeCodes.FindAnswersAll, label, mac.ToString());
    }

    /// <summary>이 서버가 IP를 준 장비가 DHCP로 쓰는 중인지. 임대가 남았어도 다른 IP를 쓰면 고정 IP로 바꾼 것이다.</summary>
    private bool UsesLease(Lease lease, IPAddress address, bool probe)
    {
        if (lease.Address.Equals(address)) return true;
        var now = _deps.Time.GetUtcNow();
        if (lease.ExpiresAt <= now) return false;
        // 묻기만 한 것은 아직 쓰는 IP가 아니다. 169.254는 DHCP와 함께 쓰는 장비가 있다
        if (probe || address.GetAddressBytes() is [169, 254, ..]) return true;
        // 받기 전에 보낸 옛 IP의 ARP가 늦게 올 수 있다
        var sinceGrant = now - (lease.ExpiresAt - _session.Config.LeaseTime);
        return sinceGrant >= TimeSpan.Zero && sinceGrant < GrantLag;
    }

    // ---- PC의 주소 ----

    /// <summary>어댑터 목록을 읽는 것은 느릴 수 있어 잠시 기억한다.</summary>
    private PcState Pc()
    {
        lock (_gate)
            if (_pc is { } cached && _deps.Time.GetElapsedTime(cached.At) < CacheTime) return cached;

        var macs = new HashSet<MacAddress> { _adapter.Mac };
        var subnets = new List<PcSubnet>();
        var known = true;
        try
        {
            macs.UnionWith(_deps.PcMacs());
            subnets.AddRange(_deps.PcSubnets());
            foreach (var a in _deps.Adapters.GetAdapters())
            {
                macs.Add(a.Mac);
                foreach (var address in a.Addresses.Prepend(a.Address).OfType<IPAddress>())
                {
                    if (subnets.Any(s => s.AdapterId == a.Id && s.Address.Equals(address))) continue;
                    // 대표 주소가 아니면 접두사를 알 수 없어 흔한 크기로 본다
                    var prefix = address.Equals(a.Address) && a.PrefixLength > 0 ? a.PrefixLength
                        : address.GetAddressBytes() is [169, 254, ..] ? 16 : SweepPrefix;
                    subnets.Add(new(a.Id, a.Name, address, prefix));
                }
            }
        }
        catch (Exception e)
        {
            known = false;
            System.Diagnostics.Trace.TraceWarning("Cannot list adapters: {0}", e.Message);
        }
        var state = new PcState(macs, subnets, known, _deps.Time.GetTimestamp());
        lock (_gate) _pc = state;
        return state;
    }

    private void ForgetPc()
    {
        lock (_gate) _pc = null;
    }

    private AdapterInfo Current()
        => _deps.Adapters.GetAdapters().FirstOrDefault(a => a.Id == Id)
           ?? throw new IOException("The adapter is gone");

    private IReadOnlyList<PcSubnet> OtherSubnets() => Pc().Subnets.Where(s => s.AdapterId != Id).ToList();

    /// <summary>이 어댑터에 있는 주소와 접두사. 훑느라 넣은 임시 IP는 곧 사라지므로 뺀다.</summary>
    private List<(IPAddress Address, int Prefix)> OwnAddresses(AdapterInfo adapter)
    {
        var result = new List<(IPAddress, int)> { (_server, _serverPrefix) };
        lock (_gate) result.AddRange(_connected.Select(p => (p.Key, p.Value)));
        var known = result.Select(r => r.Item1).ToHashSet();
        result.AddRange(Pc().Subnets.Where(s => s.AdapterId == Id && !known.Contains(s.Address))
            .Select(s => (s.Address, s.PrefixLength)));
        IPAddress? sweep;
        lock (_gate) sweep = _sweepAddress;
        // 방금 사라진 주소는 쓰지 않는다
        return result.Where(r => adapter.HasAddress(r.Item1) && !r.Item1.Equals(sweep)).ToList();
    }

    // ---- 훑기 ----

    public void CancelFind()
    {
        lock (_gate) _ = _find?.CancelAsync();
    }

    public async Task<bool> FindAsync(IReadOnlyList<string> subnets, CancellationToken cancel)
    {
        if (!StaticSubnets.TryParse(subnets, out var networks))
        {
            Fail(ErrorCodes.FindInvalid);
            return false;
        }
        if (Join() is not { } job)
        {
            Fail(ErrorCodes.StaticNotRunning);
            return false;
        }
        CancellationTokenSource? find = null;
        lock (_gate)
            if (_find is null) _find = find = CancellationTokenSource.CreateLinkedTokenSource(_close.Token, cancel);
        if (find is null)
        {
            job.SetResult();
            Fail(ErrorCodes.FindBusy);
            return false;
        }

        // 여기까지는 곧바로 취소를 부를 수 있게 동기로 한다
        var token = find.Token;
        var done = 0;
        lock (_gate) _toldInFind = [];
        try
        {
            await Task.Yield();
            foreach (var network in networks)
            {
                token.ThrowIfCancellationRequested();
                var label = $"{network}/{SweepPrefix}";
                _host.Raise(Id, new FindProgress(done + 1, networks.Count, label, false));
                var adapter = Current();
                if (!adapter.IsUp)
                {
                    Fail(ErrorCodes.NoLink, adapter.Name);
                    return false;
                }
                await SweepAsync(adapter, network, label, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                done++;
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.FindFailed, ErrorText.Reason(e));
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _find = null;
                _toldInFind = null;
            }
            find.Dispose();
            _host.Raise(Id, new FindProgress(done, networks.Count, null, true));
            job.SetResult();
        }
    }

    private async Task SweepAsync(AdapterInfo adapter, IPAddress network, string label, CancellationToken token)
    {
        ForgetPc();
        // 대역 전체에 바로 닿는 주소가 이미 있으면 임시 IP가 필요 없다
        var existing = OwnAddresses(adapter)
            .FirstOrDefault(a => a.Prefix <= SweepPrefix && Ipv4.SameSubnet(a.Address, network, SweepPrefix)).Address;
        if (existing is not null)
        {
            await ProbeAllAsync(adapter, network, label, existing, token).ConfigureAwait(false);
            return;
        }

        if (!Pc().Known)
        {
            Tell(NoticeCodes.FindSkippedFailed, label, UnknownSubnets);
            return;
        }
        if (_host.ReserveSubnet(_session, network, SweepPrefix, OtherSubnets()) is { } other)
        {
            Tell(NoticeCodes.FindSkippedOverlap, label, other);
            return;
        }
        try
        {
            var source = await AddAsync(adapter, CandidatesFor(network, SweepPrefix, null), SweepPrefix, sweep: true, token)
                .ConfigureAwait(false);
            if (source is null)
            {
                Tell(NoticeCodes.FindSkippedFailed, label, "No free address");
                return;
            }
            try
            {
                await ProbeAllAsync(adapter, network, label, source, token).ConfigureAwait(false);
            }
            finally
            {
                await RemoveAsync(adapter, source).ConfigureAwait(false);
            }
        }
        finally
        {
            _host.ReleaseSubnet(_session, network, SweepPrefix);
        }
    }

    private async Task ProbeAllAsync(AdapterInfo adapter, IPAddress network, string label, IPAddress source,
        CancellationToken token)
    {
        var mine = Pc().Subnets.Select(s => s.Address).Append(source).ToHashSet();
        var first = Ipv4.ToUInt(network);
        var targets = Enumerable.Range(1, 254).Select(i => Ipv4.FromUInt(first + (uint)i)).Where(a => !mine.Contains(a));
        using var probe = _deps.CreateSweepProbe(adapter, source);
        var sweep = new Sweep(first);
        lock (_gate) _sweeping = sweep;
        var completed = false;
        try
        {
            await Parallel.ForEachAsync(targets,
                new ParallelOptions { MaxDegreeOfParallelism = SweepThreads, CancellationToken = token },
                async (target, c) =>
                {
                    if (await probe.ProbeAsync(target, c).ConfigureAwait(false) is { IsUnicastDevice: true } mac)
                        Consider(mac, target, probe: false, answered: true);
                }).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            // 취소되어도 그때까지 모인 것은 알린다
            Flush(sweep, label, completed);
        }
    }

    // ---- 연결 ----

    public async Task<bool> ConnectAsync(IPAddress device, int prefix, CancellationToken cancel)
    {
        if (Join() is not { } job)
        {
            Fail(ErrorCodes.StaticNotRunning);
            return false;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_close.Token, cancel);
        var token = linked.Token;
        var held = false;
        try
        {
            await Task.Yield();
            await _connect.WaitAsync(token).ConfigureAwait(false);
            held = true;
            ForgetPc();
            if (!IsConnectable(device, prefix))
            {
                Fail(ErrorCodes.ConnectInvalid, device.ToString());
                return false;
            }
            var adapter = Current();
            if (OwnAddresses(adapter).Any(a => a.Prefix is > 0 and <= 32 && Ipv4.SameSubnet(a.Address, device, prefix)
                    && Ipv4.SameSubnet(a.Address, device, a.Prefix)))
                return true;
            int count;
            lock (_gate) count = _connected.Count;
            if (count >= MaxConnected)
            {
                Fail(ErrorCodes.ConnectLimit, MaxConnected.ToString(CultureInfo.InvariantCulture));
                return false;
            }
            if (!Pc().Known)
            {
                Fail(ErrorCodes.ConnectFailed, UnknownSubnets);
                return false;
            }
            if (_host.ReserveSubnet(_session, device, prefix, OtherSubnets()) is { } other)
            {
                var network = Ipv4.FromUInt(Ipv4.ToUInt(device) & Ipv4.Mask(prefix));
                Fail(ErrorCodes.ConnectOverlap, other, string.Create(CultureInfo.InvariantCulture, $"{network}/{prefix}"));
                return false;
            }
            var added = false;
            try
            {
                var address = await AddAsync(adapter, CandidatesFor(device, prefix, device), prefix, sweep: false, token)
                    .ConfigureAwait(false);
                if (address is null)
                {
                    Fail(ErrorCodes.ConnectFailed, "No free address");
                    return false;
                }
                added = true;
                Tell(NoticeCodes.StaticAddressAdded,
                    string.Create(CultureInfo.InvariantCulture, $"{address}/{prefix}"), device.ToString());
                return true;
            }
            finally
            {
                if (!added) _host.ReleaseSubnet(_session, device, prefix);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.ConnectFailed, ErrorText.Reason(e));
            return false;
        }
        finally
        {
            if (held) _connect.Release();
            job.SetResult();
        }
    }

    private bool IsConnectable(IPAddress device, int prefix)
    {
        if (prefix is < MinPrefix or > MaxPrefix || !ArpPacket.IsDeviceAddress(device)) return false;
        var host = Ipv4.ToUInt(device) & ~Ipv4.Mask(prefix);
        return host != 0 && host != ~Ipv4.Mask(prefix) && !device.Equals(_server)
            && !Pc().Subnets.Any(s => s.Address.Equals(device));
    }

    // ---- 임시 IP ----

    /// <summary>대역의 높은 주소부터. PC와 장비가 쓰는 것은 뺀다.</summary>
    private IEnumerable<IPAddress> CandidatesFor(IPAddress inSubnet, int prefix, IPAddress? device)
    {
        var mask = Ipv4.Mask(prefix);
        var value = Ipv4.ToUInt(inSubnet);
        uint network = value & mask, broadcast = network | ~mask;
        var top = Math.Min(broadcast - 1, (value & 0xFFFFFF00) + 250);
        if (top <= network) top = broadcast - 1;
        var found = 0;
        for (var at = top; at > network && found < Candidates; at--)
        {
            var address = Ipv4.FromUInt(at);
            if (address.Equals(device) || address.Equals(_server)) continue;
            bool heard;
            lock (_gate) heard = _observed.Contains(address);
            if (heard || Pc().Subnets.Any(s => s.Address.Equals(address))) continue;
            found++;
            yield return address;
        }
    }

    /// <summary>
    /// 후보 중 쓰이지 않는 주소를 하나 더한다. 모두 쓰이면 null. 추가하기 전에 복원 파일에 적으며,
    /// 적지 못하면 추가하지 않는다.
    /// </summary>
    private async Task<IPAddress?> AddAsync(AdapterInfo adapter, IEnumerable<IPAddress> candidates, int prefix, bool sweep,
        CancellationToken token)
    {
        foreach (var address in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (await _deps.IsAddressInUse(adapter, address, token).ConfigureAwait(false)) continue;
            await _addresses.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                await RecordAsync(adapter, address, prefix, token).ConfigureAwait(false);
                try
                {
                    lock (_gate)
                        if (sweep) _sweepAddress = address;
                    await _deps.Addresses.AddTemporaryAsync(adapter, address, prefix, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is AddressAlreadyPresentException or AddressConflictException)
                {
                    // 넣지 않은 주소는 기록에서 빼고 지우지 않는다
                    Unrecord(address);
                    continue;
                }
                catch
                {
                    await AbandonAsync(adapter, address).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    ForgetPc();
                }
                if (!sweep)
                    lock (_gate) _connected[address] = prefix;
            }
            finally
            {
                _addresses.Release();
            }

            var used = false;
            var checkedOut = false;
            try
            {
                used = await _deps.IsAddressInUse(adapter, address, token).ConfigureAwait(false);
                lock (_gate) used |= _observed.Contains(address);
                checkedOut = true;
            }
            finally
            {
                if (!checkedOut || used) await RemoveAsync(adapter, address).ConfigureAwait(false);
            }
            if (!used) return address;
        }
        return null;
    }

    /// <summary>_addresses를 쥐고 부른다.</summary>
    private async Task RecordAsync(AdapterInfo adapter, IPAddress address, int prefix, CancellationToken token)
    {
        // PC가 고정 IP라 항목이 없던 어댑터에도 항목을 만든다
        var entry = _entry
            ?? (await _deps.Addresses.CaptureAsync(adapter, token).ConfigureAwait(false)) with { Addresses = [] };
        // 임시 IP만 지우는 항목이 사용자의 연결을 다시 켜면 안 된다
        if (!_owned) entry = entry with { PreviousConnection = null };
        // 앞서 기록에 남은 같은 주소가 있으면 바꾼다. 중복은 저장하지 못한다
        entry = entry with { Addresses = [.. entry.Addresses.Where(a => !a.Address.Equals(address)), new AddedAddress(address, prefix)] };
        _deps.Restore.Save(entry);
        _entry = entry;
    }

    /// <summary>_addresses를 쥐고 부른다. 기록을 고치지 못해도 기억에서는 빼 그 주소를 지우지 않게 한다.</summary>
    private void Unrecord(IPAddress address)
    {
        lock (_gate)
            if (address.Equals(_sweepAddress)) _sweepAddress = null;
        if (_entry is not { } entry) return;
        entry = entry with { Addresses = [.. entry.Addresses.Where(a => !a.Address.Equals(address))] };
        _entry = entry;
        try
        {
            if (entry.Addresses.Count == 0 && !_hadEntry)
            {
                _deps.Restore.Delete(entry.AdapterId);
                _entry = null;
            }
            else _deps.Restore.Save(entry);
        }
        catch (Exception e)
        {
            // 항목이 남아 있으면 서버가 끝날 때 다시 지운다
            System.Diagnostics.Trace.TraceWarning("Cannot update the restore file: {0}", e.Message);
        }
    }

    /// <summary>
    /// 추가가 실패하거나 취소되었다. 주소가 없는 것이 확실할 때만 기록에서 빼고, 아니면 남겨 끝날 때 지운다.
    /// _addresses를 쥐고 부른다.
    /// </summary>
    private async Task AbandonAsync(AdapterInfo adapter, IPAddress address)
    {
        try
        {
            await _deps.Addresses.RemoveTemporaryAsync(adapter, address, CancellationToken.None).ConfigureAwait(false);
            if (!Current().HasAddress(address)) Unrecord(address);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot remove {0}: {1}", address, e.Message);
        }
    }

    /// <summary>취소하지 않는다. 지우지 못하면 기록에 남긴다.</summary>
    private async Task RemoveAsync(AdapterInfo adapter, IPAddress address)
    {
        await _addresses.WaitAsync().ConfigureAwait(false);
        try
        {
            await _deps.Addresses.RemoveTemporaryAsync(adapter, address, CancellationToken.None).ConfigureAwait(false);
            Unrecord(address);
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.TemporaryRemoveFailed, address.ToString(), ErrorText.Reason(e));
        }
        finally
        {
            lock (_gate)
            {
                _connected.Remove(address);
                if (address.Equals(_sweepAddress)) _sweepAddress = null;
            }
            ForgetPc();
            _addresses.Release();
        }
    }

    private void Tell(string code, params string[] args) => _host.Raise(Id, new SessionNotice(code, args));

    private void Fail(string code, params string[] args) => _host.Raise(Id, new SessionError(code, args));
}
