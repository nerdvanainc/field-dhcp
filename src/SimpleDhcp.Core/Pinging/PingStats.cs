namespace SimpleDhcp.Core.Pinging;

/// <summary>PING 한 번. 실패면 Ms는 null이다.</summary>
public sealed record PingSample(DateTimeOffset Time, double? Ms, string? Error);

/// <summary>PING 누적 통계. 한 스레드(화면)에서만 쓴다.</summary>
public sealed class PingStats
{
    private const int RecentLimit = 60;

    private readonly List<PingSample> recent = new();
    private double sum;

    public int Sent { get; private set; }
    public int Received { get; private set; }
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;
    public double? Min { get; private set; }
    public double? Avg => Received == 0 ? null : sum / Received;
    public double? Max { get; private set; }
    public double? Last { get; private set; }
    /// <summary>오래된 것부터 최대 60개.</summary>
    public IReadOnlyList<PingSample> Recent => recent;

    public void Add(PingSample s)
    {
        if (recent.Count == RecentLimit) recent.RemoveAt(0);
        recent.Add(s);
        Sent++;
        Last = s.Ms;
        if (s.Ms is not { } ms) return;
        Received++;
        sum += ms;
        Min = Min is { } min ? Math.Min(min, ms) : ms;
        Max = Max is { } max ? Math.Max(max, ms) : ms;
    }

    public void Reset()
    {
        recent.Clear();
        sum = 0;
        Sent = Received = 0;
        Min = Max = Last = null;
    }
}
