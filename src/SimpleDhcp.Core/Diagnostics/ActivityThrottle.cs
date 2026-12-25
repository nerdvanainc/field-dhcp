using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Core.Diagnostics;

/// <summary>
/// 장비가 요청을 쏟아도 화면으로 가는 알림이 밀리지 않게 한다. 진단이 틀려지지 않도록 다음을 지킨다.
/// 알린 OFFER에 대한 REQUEST는 반드시 알리고, 그 REQUEST를 알릴 자리가 없으면 OFFER부터 알리지 않는다.
/// </summary>
public sealed class ActivityThrottle(TimeProvider time)
{
    private const int MaxRecent = 32, MaxWaiting = 64;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    /// <summary>창 안에서 알린 (장비, 종류)의 시각.</summary>
    private readonly Dictionary<(MacAddress Mac, DhcpActivityKind Kind), DateTimeOffset> _recent = [];
    private readonly HashSet<MacAddress> _recentMacs = [];
    /// <summary>OFFER를 알리고 REQUEST를 기다리는 장비.</summary>
    private readonly Dictionary<MacAddress, DateTimeOffset> _waiting = [];
    private DateTimeOffset _exhausted = DateTimeOffset.MinValue;

    public bool Allow(DhcpActivity activity)
    {
        var (kind, mac) = (activity.Kind, activity.Mac);
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Prune(now);
            if (kind == DhcpActivityKind.Request && _waiting.Remove(mac)) return true;
            if (_recent.ContainsKey((mac, kind))) return false;
            if (!_recentMacs.Contains(mac) && _recentMacs.Count >= MaxRecent) return false;
            if (kind == DhcpActivityKind.Offer)
            {
                if (!_waiting.ContainsKey(mac) && _waiting.Count >= MaxWaiting) return false;
                _waiting[mac] = now;
                _exhausted = DateTimeOffset.MinValue;
            }
            _recent[(mac, kind)] = now;
            _recentMacs.Add(mac);
            return true;
        }
    }

    public bool AllowPoolExhausted()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (now - _exhausted < Window) return false;
            _exhausted = now;
            return true;
        }
    }

    /// <summary>링크가 끊기면 진단이 처음부터이므로 여기서도 잊는다.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _recent.Clear();
            _recentMacs.Clear();
            _waiting.Clear();
            _exhausted = DateTimeOffset.MinValue;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        var removed = false;
        foreach (var (key, at) in _recent.ToArray())
            if (now - at >= Window) removed |= _recent.Remove(key);
        if (removed)
        {
            _recentMacs.Clear();
            foreach (var key in _recent.Keys) _recentMacs.Add(key.Mac);
        }
        foreach (var (mac, at) in _waiting.ToArray())
            if (now - at > ConnectionAdvisor.OfferMemory) _waiting.Remove(mac);
    }
}
