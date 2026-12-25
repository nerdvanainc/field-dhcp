using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Core.Tftp;

/// <summary>
/// 69번으로 온 것 가운데 화면 프로세스에 넘길 것을 고른다. 권한 프로세스에서 쓰며 파일은 다루지 않는다.
/// 같은 대역의 장비가 보낸 RRQ와 WRQ만, 크기와 횟수를 제한해서 넘긴다. 어댑터 하나에 하나다.
/// </summary>
public sealed class TftpRequestGate(IPAddress server, int prefix, TimeProvider time)
{
    /// <summary>RFC 2347의 요청 크기 상한.</summary>
    public const int MaxLength = 512;
    /// <summary>기억하는 장비 수의 상한.</summary>
    public const int MaxClients = 256;
    /// <summary>한 장비가 한꺼번에 보낼 수 있는 수. 네트워크 부팅은 설정 파일 이름을 수십 개까지 차례로 찾는다.</summary>
    public const int Burst = 32;
    /// <summary>한 장비의 몫이 1초에 다시 차는 수.</summary>
    public const int PerSecond = 4;
    /// <summary>모든 장비를 합친 상한. 보낸 주소를 바꿔 가며 보내는 경우를 막는다.</summary>
    public const int TotalBurst = 64, TotalPerSecond = 32;

    private readonly Lock _gate = new();
    private readonly Dictionary<IPAddress, (double Tokens, DateTimeOffset At)> _buckets = [];
    private (double Tokens, DateTimeOffset At) _total = (TotalBurst, time.GetUtcNow());

    /// <summary>횟수를 기억하는 장비 수.</summary>
    public int Tracked
    {
        get { lock (_gate) return _buckets.Count; }
    }

    public bool Accept(ReadOnlySpan<byte> data, IPEndPoint from)
    {
        if (data.Length > MaxLength || from.Port == 0 || from.Address.AddressFamily != AddressFamily.InterNetwork
            || from.Address.Equals(server)
            || !DhcpConfigRules.IsHost(Ipv4.ToUInt(from.Address), Ipv4.ToUInt(server), prefix))
            return false;
        // 요청이 아닌 것은 횟수를 쓰지 않는다
        return TftpPacket.TryParse(data, out var packet) && packet is TftpRequest && Take(from.Address);
    }

    private bool Take(IPAddress source)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            double tokens = Burst;
            if (_buckets.TryGetValue(source, out var bucket))
                tokens = Refill(bucket, now, Burst, PerSecond);
            // 가득 차면 가장 오래 조용한 장비를 잊는다
            else if (_buckets.Count >= MaxClients) _buckets.Remove(_buckets.MinBy(p => p.Value.At).Key);
            var total = Refill(_total, now, TotalBurst, TotalPerSecond);
            var allowed = tokens >= 1 && total >= 1;
            _buckets[source] = (allowed ? tokens - 1 : tokens, now);
            _total = (allowed ? total - 1 : total, now);
            return allowed;
        }
    }

    private static double Refill((double Tokens, DateTimeOffset At) bucket, DateTimeOffset now, int burst, int perSecond)
        => Math.Min(burst, bucket.Tokens + Math.Max(0, (now - bucket.At).TotalSeconds) * perSecond);
}
