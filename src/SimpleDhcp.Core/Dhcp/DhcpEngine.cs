using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SimpleDhcp.Core.Dhcp;

/// <summary>
/// DHCP 서버의 상태와 판단. 소켓은 쓰지 않는다. HandleAsync는 순차 호출이 전제이고,
/// Leases와 SetReservations는 다른 스레드에서 불러도 된다.
/// </summary>
public sealed class DhcpEngine
{
    private const int ClientPort = 68, MaxHostName = 63;
    private const byte OptSubnetMask = 1, OptRouter = 3, OptDns = 6, OptHostName = 12, OptTimeServer = 42, OptRequestedIp = 50,
        OptLeaseTime = 51, OptServerId = 54, OptRenewalTime = 58, OptRebindingTime = 59,
        OptBootServer = 66, OptBootFile = 67;
    private static readonly TimeSpan OfferTime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DeclineTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(500);
    private const int MaxOfferHistory = 1024;

    private readonly DhcpServerConfig _config;
    private readonly Func<IPAddress, CancellationToken, Task<MacAddress?>> _probe;
    private readonly TimeProvider _time;
    private readonly uint _server, _poolFirst, _poolLast;

    // 아래 상태는 _gate로 보호한다
    private readonly Lock _gate = new();
    private readonly Dictionary<MacAddress, Lease> _leases = [];
    private readonly Dictionary<MacAddress, (IPAddress Address, DateTimeOffset Until)> _offers = [];
    private readonly Dictionary<IPAddress, DateTimeOffset> _declined = [];
    /// <summary>만료된 제안을 지운 뒤에 늦게 오는 DECLINE을 알아보기 위한 것.</summary>
    private readonly Dictionary<MacAddress, IPAddress> _offerHistory = [];
    private readonly Queue<MacAddress> _offerOrder = new();
    /// <summary>probe에서 다른 장비가 쓰고 있던 예약. 갱신을 거절해도 옮길 곳이 없다.</summary>
    private readonly HashSet<MacAddress> _occupiedReservations = [];
    private Dictionary<MacAddress, IPAddress> _reservations;
    private volatile bool _timeServer;
    private volatile string? _bootFile;

    /// <param name="probe">주소에 응답하는 장비의 MAC. 없으면 null. 500ms를 넘기면 끊는다.</param>
    public DhcpEngine(DhcpServerConfig config, IEnumerable<Lease> known, Func<IPAddress, CancellationToken, Task<MacAddress?>> probe, TimeProvider time)
    {
        if (DhcpConfigRules.Validate(config) is { } error) throw new ArgumentException($"Invalid DHCP config: {error}", nameof(config));
        _config = config;
        _probe = probe;
        _time = time;
        _server = Ipv4.ToUInt(config.ServerAddress);
        _poolFirst = Ipv4.ToUInt(config.PoolFirst);
        _poolLast = Ipv4.ToUInt(config.PoolLast);
        _reservations = new(config.Reservations);
        _timeServer = config.TimeServer;
        _bootFile = config.BootFile;

        // MAC과 주소가 겹치면 늦게 만료되는 기록을 남긴다
        // PC 시계가 앞서 있을 때 저장한 기록이 주소를 계속 막지 않게 만료 시각을 줄인다
        var latest = time.GetUtcNow() + config.LeaseTime;
        var addresses = new HashSet<IPAddress>();
        foreach (var lease in known.OrderByDescending(l => l.ExpiresAt))
            if (lease.Mac.IsUnicastDevice && IsUsable(lease.Address) && !_leases.ContainsKey(lease.Mac) && addresses.Add(lease.Address))
                _leases[lease.Mac] = lease.ExpiresAt > latest ? lease with { ExpiresAt = latest } : lease;
    }

    public IReadOnlyList<Lease> Leases
    {
        get { lock (_gate) return _leases.Values.ToArray(); }
    }

    /// <summary>시간 서버를 열거나 잃었을 때 옵션 42를 넣고 뺀다.</summary>
    public void SetTimeServer(bool enabled) => _timeServer = enabled;

    /// <summary>TFTP 서버를 열거나 잃었을 때 부팅 정보를 넣고 뺀다. 이름은 설정 검사를 통과한 것이어야 한다.</summary>
    public void SetBootFile(string? name) => _bootFile = name;

    public void SetReservations(IReadOnlyDictionary<MacAddress, IPAddress> reservations)
    {
        lock (_gate)
        {
            _reservations = new(reservations);
            _occupiedReservations.Clear();
        }
    }

    public async Task<DhcpOutcome> HandleAsync(DhcpMessage message, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // 직접 연결이 전제라 릴레이(giaddr)를 거친 요청은 받지 않는다
        if (message.Op != 1 || !IPAddress.Any.Equals(message.GiAddr) || !message.ClientMac.IsUnicastDevice) return Ignore();
        if (message.Type == DhcpMessageType.Discover) return await DiscoverAsync(message, cancel).ConfigureAwait(false);
        if (message.Type == DhcpMessageType.Request) return await RequestAsync(message, cancel).ConfigureAwait(false);
        lock (_gate)
        {
            return message.Type switch
            {
                DhcpMessageType.Decline => Decline(message),
                DhcpMessageType.Release => Release(message),
                DhcpMessageType.Inform => Inform(message),
                _ => Ignore(),
            };
        }
    }

    private async Task<DhcpOutcome> DiscoverAsync(DhcpMessage message, CancellationToken cancel)
    {
        var mac = message.ClientMac;
        var requested = AddressOption(message, OptRequestedIp);
        var tried = new HashSet<IPAddress>();
        while (true)
        {
            IPAddress? candidate;
            lock (_gate)
            {
                candidate = NextCandidate(mac, requested, tried);
                if (candidate == null) return new(null, null, new(LeaseEventKind.PoolExhausted, null, null));
                // 임대만 남은 주소는 그사이 다른 장비가 쓸 수 있어 확인한다
                if (HasOffer(mac, candidate)) return MakeOffer(message, candidate);
            }

            var owner = await ProbeAsync(candidate, cancel).ConfigureAwait(false);

            lock (_gate)
            {
                var reserved = _reservations.TryGetValue(mac, out var r) && r.Equals(candidate);
                if (owner is { } other && other != mac)
                {
                    tried.Add(candidate);
                    if (reserved) _occupiedReservations.Add(mac);
                    continue;
                }
                if (reserved) _occupiedReservations.Remove(mac);
                // probe를 기다리는 동안 예약이 바뀌었을 수 있다
                if (CanAssign(mac, candidate)) return MakeOffer(message, candidate);
                tried.Add(candidate);
            }
        }
    }

    private async Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, timeout.Token);
            // probe가 토큰을 무시해도 기다림은 끊는다
            return await _probe(address, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>예약 → 이전 IP → 제안 중인 IP → 요청 IP → 첫 빈 IP → 가장 오래 만료된 IP.</summary>
    private IPAddress? NextCandidate(MacAddress mac, IPAddress? requested, HashSet<IPAddress> tried)
    {
        bool Ok(IPAddress a) => !tried.Contains(a) && CanAssign(mac, a);

        if (_reservations.TryGetValue(mac, out var reserved) && Ok(reserved)) return reserved;
        if (_leases.TryGetValue(mac, out var lease) && InPool(lease.Address) && Ok(lease.Address)) return lease.Address;
        if (_offers.TryGetValue(mac, out var offer) && offer.Until > Now && InPool(offer.Address) && Ok(offer.Address)) return offer.Address;

        var remembered = _leases.Values.Where(l => l.Mac != mac).Select(l => l.Address).ToHashSet();
        if (requested != null && InPool(requested) && !remembered.Contains(requested) && Ok(requested)) return requested;

        for (var value = _poolFirst; value <= _poolLast; value++)
        {
            var address = Ipv4.FromUInt(value);
            if (!remembered.Contains(address) && Ok(address)) return address;
        }
        return _leases.Values.Where(l => InPool(l.Address) && Ok(l.Address)).OrderBy(l => l.ExpiresAt)
            .Select(l => l.Address).FirstOrDefault();
    }

    private DhcpOutcome MakeOffer(DhcpMessage request, IPAddress address)
    {
        DropExpired();
        Remember(request.ClientMac, address);
        _offers[request.ClientMac] = (address, Now + OfferTime);
        return Respond(request, DhcpMessageType.Offer, address);
    }

    private void DropExpired()
    {
        var now = Now;
        foreach (var mac in _offers.Where(o => o.Value.Until <= now).Select(o => o.Key).ToList()) _offers.Remove(mac);
        foreach (var address in _declined.Where(d => d.Value <= now).Select(d => d.Key).ToList()) _declined.Remove(address);
    }

    private void Remember(MacAddress mac, IPAddress address)
    {
        if (!_offerHistory.ContainsKey(mac))
        {
            if (_offerOrder.Count >= MaxOfferHistory) _offerHistory.Remove(_offerOrder.Dequeue());
            _offerOrder.Enqueue(mac);
        }
        _offerHistory[mac] = address;
    }

    private async Task<DhcpOutcome> RequestAsync(DhcpMessage message, CancellationToken cancel)
    {
        IPAddress address;
        lock (_gate)
        {
            if (Request(message, probed: false, owner: null, out address) is { } decided) return decided;
        }
        var owner = await ProbeAsync(address, cancel).ConfigureAwait(false);
        // probe를 기다리는 동안 바뀌었을 수 있어 조건을 처음부터 다시 본다
        lock (_gate) return Request(message, probed: true, owner, out _)!;
    }

    /// <summary>_gate 안에서 부른다. null이면 address를 ARP로 확인한 뒤 다시 불러야 한다.</summary>
    private DhcpOutcome? Request(DhcpMessage message, bool probed, MacAddress? owner, out IPAddress target)
    {
        target = IPAddress.Any;
        var mac = message.ClientMac;
        var selecting = message.Options.ContainsKey(OptServerId);
        if (selecting)
        {
            if (AddressOption(message, OptServerId) is not { } serverId) return Ignore();
            if (!serverId.Equals(_config.ServerAddress))
            {
                _offers.Remove(mac);
                return new(null, null, new(LeaseEventKind.OtherServerSeen, null, serverId));
            }
        }

        var renewing = !IPAddress.Any.Equals(message.CiAddr);
        if ((renewing ? message.CiAddr : AddressOption(message, OptRequestedIp)) is not { } address) return Ignore();
        target = address;

        var offered = HasOffer(mac, address);
        // 예약이 생긴 장비가 다른 주소를 계속 쓰면 NAK로 다시 DISCOVER하게 한다
        var shouldMove = !offered && _reservations.TryGetValue(mac, out var reserved) && !reserved.Equals(address)
            && !_occupiedReservations.Contains(mac) && CanAssign(mac, reserved);
        if (shouldMove || !CanAssign(mac, address)) return Nak(message);

        // 갱신하는 장비와 방금 확인하고 제안한 주소는 다시 묻지 않는다
        if (!renewing && !offered)
        {
            if (!probed) return null;
            var mine = _reservations.TryGetValue(mac, out var own) && own.Equals(address);
            if (owner is { } other && other != mac)
            {
                // 다음 DISCOVER가 다른 주소를 받게 한다
                if (_leases.TryGetValue(mac, out var stale) && stale.Address.Equals(address)) _leases.Remove(mac);
                if (mine) _occupiedReservations.Add(mac);
                return Nak(message);
            }
            if (mine) _occupiedReservations.Remove(mac);
        }

        var now = Now;
        _leases.TryGetValue(mac, out var previous);
        var keepGrantedAt = renewing && previous != null && previous.Address.Equals(address);
        var lease = new Lease(mac, address, HostName(message) ?? previous?.HostName,
            keepGrantedAt ? previous!.GrantedAt : now, now + _config.LeaseTime);
        // 같은 주소를 기억하던 만료된 임대는 지운다
        foreach (var stale in _leases.Values.Where(l => l.Mac != mac && l.Address.Equals(address)).ToList())
            _leases.Remove(stale.Mac);
        _leases[mac] = lease;
        _offers.Remove(mac);

        return Respond(message, DhcpMessageType.Ack, address,
            new(renewing ? LeaseEventKind.Renewed : LeaseEventKind.Granted, lease, null));
    }

    private DhcpOutcome Decline(DhcpMessage message)
    {
        var mac = message.ClientMac;
        if (!IsForUs(message) || AddressOption(message, OptRequestedIp) is not { } address) return Ignore();
        // 다른 장비가 쓰는 주소를 남이 막을 수 없게 한다
        if (!IsUsable(address) || HeldByOther(mac, address) || !WasGiven(mac, address)) return Ignore();

        DropExpired();
        var now = Now;
        _declined[address] = now + DeclineTime;
        var lease = new Lease(mac, address, HostName(message), now, now);
        if (_leases.TryGetValue(mac, out var current) && current.Address.Equals(address))
        {
            lease = current with { ExpiresAt = now };
            _leases.Remove(mac);
        }
        _offers.Remove(mac);
        return new(null, null, new(LeaseEventKind.Declined, lease, null));
    }

    private DhcpOutcome Release(DhcpMessage message)
    {
        var mac = message.ClientMac;
        if (!IsForUs(message) || !_leases.TryGetValue(mac, out var lease) || !lease.Address.Equals(message.CiAddr)) return Ignore();
        lease = lease with { ExpiresAt = Now };
        _leases[mac] = lease;
        _offers.Remove(mac);
        return new(null, null, new(LeaseEventKind.Released, lease, null));
    }

    private DhcpOutcome Inform(DhcpMessage message) => Respond(message, DhcpMessageType.Ack, null);

    private DhcpOutcome Nak(DhcpMessage request)
    {
        var reply = Reply(request, DhcpMessageType.Nak);
        return new(reply, new IPEndPoint(IPAddress.Broadcast, ClientPort), null);
    }

    /// <summary>OFFER와 ACK. address가 null이면 INFORM에 대한 답이라 주소와 임대 시간을 넣지 않는다.</summary>
    private DhcpOutcome Respond(DhcpMessage request, DhcpMessageType type, IPAddress? address, LeaseEvent? leaseEvent = null)
    {
        var reply = Reply(request, type);
        if (type == DhcpMessageType.Ack) reply.CiAddr = request.CiAddr;
        reply.Options[OptSubnetMask] = Bytes(Ipv4.Mask(_config.PrefixLength));
        if (address != null)
        {
            reply.YiAddr = address;
            var seconds = (uint)_config.LeaseTime.TotalSeconds;
            reply.Options[OptLeaseTime] = Bytes(seconds);
            reply.Options[OptRenewalTime] = Bytes(seconds / 2);
            reply.Options[OptRebindingTime] = Bytes((uint)(seconds * 7UL / 8));
        }
        if (_config.SendGateway) reply.Options[OptRouter] = _config.ServerAddress.GetAddressBytes();
        if (_config.DnsServers.Count > 0) reply.Options[OptDns] = _config.DnsServers.SelectMany(d => d.GetAddressBytes()).ToArray();
        if (_timeServer) reply.Options[OptTimeServer] = _config.ServerAddress.GetAddressBytes();
        if (_bootFile is { } bootFile)
        {
            reply.SiAddr = _config.ServerAddress;
            reply.Options[OptBootServer] = Encoding.ASCII.GetBytes(_config.ServerAddress.ToString());
            reply.Options[OptBootFile] = Encoding.ASCII.GetBytes(bootFile);
            // 옛 부트로더는 옵션 67 대신 file 필드를 읽는다
            reply.BootFile = bootFile;
        }

        var target = IPAddress.Any.Equals(request.CiAddr) ? IPAddress.Broadcast : request.CiAddr;
        return new(reply, new IPEndPoint(target, ClientPort), leaseEvent);
    }

    private DhcpMessage Reply(DhcpMessage request, DhcpMessageType type)
    {
        var reply = new DhcpMessage
        {
            Op = 2, Xid = request.Xid, Flags = request.Flags, ClientMac = request.ClientMac, Type = type,
        };
        reply.Options[OptServerId] = _config.ServerAddress.GetAddressBytes();
        return reply;
    }

    private static DhcpOutcome Ignore() => new(null, null, null);

    private DateTimeOffset Now => _time.GetUtcNow();

    private bool IsUsable(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var value = Ipv4.ToUInt(address);
        return value != _server && DhcpConfigRules.IsHost(value, _server, _config.PrefixLength);
    }

    private bool InPool(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetwork && Ipv4.ToUInt(address) is var v && v >= _poolFirst && v <= _poolLast;

    /// <summary>범위 안이거나 자기 예약이고, 제외되었거나 남의 것이 아닌 주소.</summary>
    private bool CanAssign(MacAddress mac, IPAddress address)
    {
        if (!IsUsable(address)) return false;
        var mine = _reservations.TryGetValue(mac, out var reserved) && reserved.Equals(address);
        if (!mine && (!InPool(address) || _reservations.Values.Contains(address))) return false;
        if (_declined.TryGetValue(address, out var until) && until > Now) return false;
        return !HeldByOther(mac, address);
    }

    private bool HeldByOther(MacAddress mac, IPAddress address)
    {
        var now = Now;
        return _leases.Values.Any(l => l.Mac != mac && l.ExpiresAt > now && l.Address.Equals(address))
            || _offers.Any(o => o.Key != mac && o.Value.Until > now && o.Value.Address.Equals(address));
    }

    private bool HasOffer(MacAddress mac, IPAddress address)
        => _offers.TryGetValue(mac, out var o) && o.Until > Now && o.Address.Equals(address);

    /// <summary>이 장비에 제안했거나 임대한 적이 있는 주소인지.</summary>
    private bool WasGiven(MacAddress mac, IPAddress address)
        => (_leases.TryGetValue(mac, out var lease) && lease.Address.Equals(address))
           || (_offerHistory.TryGetValue(mac, out var offered) && offered.Equals(address));

    /// <summary>server-id가 없거나 우리 것인지.</summary>
    private bool IsForUs(DhcpMessage message)
        => !message.Options.ContainsKey(OptServerId) || _config.ServerAddress.Equals(AddressOption(message, OptServerId));

    private static IPAddress? AddressOption(DhcpMessage message, byte code)
        => message.Options.TryGetValue(code, out var v) && v.Length == 4 ? new IPAddress(v) : null;

    /// <summary>장비가 보낸 문자열이라 제어 문자를 지우고 길이를 제한한다.</summary>
    private static string? HostName(DhcpMessage message)
    {
        if (!message.Options.TryGetValue(OptHostName, out var raw)) return null;
        var name = new string(Encoding.UTF8.GetString(raw).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > MaxHostName)
            name = name[..(char.IsHighSurrogate(name[MaxHostName - 1]) ? MaxHostName - 1 : MaxHostName)];
        return name.Length == 0 ? null : name;
    }

    private static byte[] Bytes(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }
}
