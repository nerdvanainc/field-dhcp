using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Core.Ntp;

/// <summary>
/// 어댑터 하나의 시간 서버 판단. 같은 대역에서 온 요청에만 답하고, 장비별 요청 횟수와 화면 알림 빈도를 제한한다.
/// 소켓은 쓰지 않는다.
/// </summary>
public sealed class NtpService(IPAddress server, int prefix, TimeProvider time)
{
    /// <summary>기억하는 장비 수의 상한.</summary>
    public const int MaxClients = 256;
    /// <summary>한꺼번에 답하는 수. iburst(2초 간격 8개)보다 넉넉하다.</summary>
    private const double Burst = 16;
    /// <summary>하나가 다시 채워지는 시간.</summary>
    private static readonly TimeSpan Refill = TimeSpan.FromSeconds(2);
    /// <summary>같은 장비의 "시각을 받아 감"을 다시 알리기까지의 시간.</summary>
    public static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<IPAddress, (double Tokens, DateTimeOffset At)> _buckets = [];
    private readonly Dictionary<IPAddress, DateTimeOffset> _reported = [];

    /// <summary>횟수를 기억하는 장비 수.</summary>
    public int Tracked
    {
        get { lock (_gate) return _buckets.Count; }
    }

    /// <summary>보낼 응답. 답하지 않으면 null.</summary>
    public byte[]? Handle(ReadOnlySpan<byte> request, IPAddress source, DateTimeOffset received)
    {
        if (!IsNeighbor(source)) return null;
        // 답할 요청인지 먼저 본다. 아닌 것은 장비의 횟수를 쓰지 않는다
        var reply = NtpResponder.Respond(request, received, time);
        return reply is not null && Take(source) ? reply : null;
    }

    /// <summary>화면에 알릴 차례인지. 알린다고 답하면 그때를 기억한다.</summary>
    public bool ShouldReport(IPAddress source)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_reported.TryGetValue(source, out var last) && now - last < ReportInterval) return false;
            if (!_reported.ContainsKey(source) && _reported.Count >= MaxClients)
            {
                foreach (var (key, at) in _reported.ToArray())
                    if (now - at >= ReportInterval) _reported.Remove(key);
                // 가득 차면 알리지 않는다. 화면 표시일 뿐이라 응답에는 영향이 없다
                if (_reported.Count >= MaxClients) return false;
            }
            _reported[source] = now;
            return true;
        }
    }

    private bool IsNeighbor(IPAddress source)
        => source.AddressFamily == AddressFamily.InterNetwork
            && DhcpConfigRules.IsHost(Ipv4.ToUInt(source), Ipv4.ToUInt(server), prefix);

    private bool Take(IPAddress source)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            double tokens = Burst;
            if (_buckets.TryGetValue(source, out var bucket))
                tokens = Math.Min(Burst, bucket.Tokens + Math.Max(0, (now - bucket.At) / Refill));
            // 가득 차면 가장 오래 조용한 장비를 잊는다. 새 장비를 막지 않는 쪽을 택한다
            else if (_buckets.Count >= MaxClients) _buckets.Remove(_buckets.MinBy(p => p.Value.At).Key);
            var allowed = tokens >= 1;
            _buckets[source] = (allowed ? tokens - 1 : tokens, now);
            return allowed;
        }
    }
}
