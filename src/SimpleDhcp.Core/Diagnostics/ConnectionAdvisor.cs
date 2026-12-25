using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Core.Diagnostics;

/// <summary>NoRequest는 작업 5의 [고정 IP 장비 찾기]를 붙일 자리다.</summary>
public enum AdviceKind { NoLink, NoRequest, OfferNotAccepted, PoolExhausted, LinkFlapping, SlowLink }

/// <param name="SpeedMbps">SlowLink일 때만 10 또는 100.</param>
public sealed record Advice(AdviceKind Kind, int SpeedMbps = 0);

/// <summary>
/// "왜 IP를 받지 못하는가"의 추정(설계 10장). 시각과 사건만 받으며 OS를 부르지 않는다.
/// 서버가 동작 중이고 IP를 가진 장비가 없을 때만 안내가 있다. 한 스레드에서 부른다.
/// </summary>
public sealed class ConnectionAdvisor(TimeProvider time)
{
    private const int MaxTracked = 64, FlapCount = 3;
    private static readonly TimeSpan NoRequestAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NoAnswerAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FlapWindow = TimeSpan.FromMinutes(2);
    /// <summary>제안이 이만큼 되풀이되지 않으면 그 장비는 사라진 것으로 본다. ActivityThrottle의 기억 시간과 같다.</summary>
    internal static readonly TimeSpan OfferMemory = TimeSpan.FromSeconds(90);

    private readonly Dictionary<MacAddress, (DateTimeOffset First, DateTimeOffset Last)> _offers = [];
    private readonly HashSet<MacAddress> _granted = [];
    private readonly Queue<DateTimeOffset> _drops = new();
    private bool _running, _linkUp, _requested, _exhausted, _staticFound;
    private DateTimeOffset _linkSince;
    private long? _speed;

    /// <summary>서버가 동작을 시작했다. 링크는 끊겼다는 알림이 오기 전까지 있는 것으로 본다.</summary>
    public void Start()
    {
        _offers.Clear();
        _granted.Clear();
        _drops.Clear();
        _running = _linkUp = true;
        _requested = _exhausted = _staticFound = false;
        _linkSince = time.GetUtcNow();
    }

    public void Stop() => _running = false;

    public void SetLink(bool up)
    {
        if (!_running || up == _linkUp) return;
        _linkUp = up;
        var now = time.GetUtcNow();
        if (up)
        {
            _linkSince = now;
            return;
        }
        _drops.Enqueue(now);
        while (_drops.Count > FlapCount) _drops.Dequeue();
        // 케이블을 뽑았거나 장비를 바꿨을 수 있으므로 처음부터 다시 본다
        _offers.Clear();
        _granted.Clear();
        _requested = _exhausted = _staticFound = false;
    }

    /// <summary>고정 IP 장비를 찾았다. DHCP 요청이 없는 까닭을 더 묻지 않는다.</summary>
    public void StaticFound() => _staticFound = true;

    /// <param name="bitsPerSecond">모르거나 유선이 아니면 null.</param>
    public void SetSpeed(long? bitsPerSecond) => _speed = bitsPerSecond;

    public void Observe(DhcpActivity activity)
    {
        if (!_running) return;
        var now = time.GetUtcNow();
        switch (activity.Kind)
        {
            case DhcpActivityKind.Discover:
                _requested = true;
                break;
            case DhcpActivityKind.Request:
                _requested = true;
                _offers.Remove(activity.Mac);
                break;
            case DhcpActivityKind.Offer:
                // 빈도 제한으로 DISCOVER 알림이 빠졌어도 제안했다면 요청이 있었다
                _requested = true;
                _exhausted = false;
                Forget(now);
                if (_offers.TryGetValue(activity.Mac, out var offer)) _offers[activity.Mac] = (offer.First, now);
                else if (_offers.Count < MaxTracked) _offers[activity.Mac] = (now, now);
                break;
        }
    }

    public void Granted(MacAddress mac)
    {
        if (!_running) return;
        _offers.Remove(mac);
        _exhausted = false;
        if (_granted.Count < MaxTracked) _granted.Add(mac);
    }

    /// <summary>반납했거나 거절해서 그 장비는 IP가 없다.</summary>
    public void Released(MacAddress mac) => _granted.Remove(mac);

    public void PoolExhausted()
    {
        if (_running) _exhausted = true;
    }

    /// <summary>지금 시각의 안내. 없으면 null.</summary>
    public Advice? Current
    {
        get
        {
            if (!_running || _granted.Count > 0) return null;
            var now = time.GetUtcNow();
            while (_drops.TryPeek(out var oldest) && now - oldest > FlapWindow) _drops.Dequeue();
            if (_drops.Count >= FlapCount) return new(AdviceKind.LinkFlapping);
            if (!_linkUp) return new(AdviceKind.NoLink);
            if (_exhausted) return new(AdviceKind.PoolExhausted);
            Forget(now);
            if (_offers.Values.Any(o => now - o.First >= NoAnswerAfter)) return new(AdviceKind.OfferNotAccepted);
            if (!_requested && !_staticFound && now - _linkSince >= NoRequestAfter) return new(AdviceKind.NoRequest);
            return _speed is 10_000_000 or 100_000_000 ? new(AdviceKind.SlowLink, (int)(_speed.Value / 1_000_000)) : null;
        }
    }

    private void Forget(DateTimeOffset now)
    {
        foreach (var (mac, offer) in _offers.ToArray())
            if (now - offer.Last > OfferMemory) _offers.Remove(mac);
    }
}
