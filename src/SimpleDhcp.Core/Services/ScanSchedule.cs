using System.Net;

namespace SimpleDhcp.Core.Services;

/// <summary>
/// IP를 준 장비를 부여 뒤 2, 10, 30, 90초에 확인하게 한다. 부팅 중에는 서비스가 늦게 열리기 때문이다.
/// 같은 장비에는 한 번에 하나만 실행하고, 실행 중에 지나간 시각은 끝난 뒤 한 번으로 합친다.
/// </summary>
public sealed class ScanSchedule : IDisposable
{
    private static readonly int[] Seconds = [2, 10, 30, 90];

    private sealed class Entry(IPAddress address)
    {
        public readonly IPAddress Address = address;
        public readonly CancellationTokenSource Cancel = new();
        public readonly List<ITimer> Timers = [];
        public bool Due;

        public void Stop()
        {
            foreach (var timer in Timers) timer.Dispose();
            Cancel.Cancel();
        }
    }

    private readonly TimeProvider time;
    private readonly Func<MacAddress, IPAddress, CancellationToken, Task> scan;
    private readonly Lock gate = new();
    private readonly Dictionary<MacAddress, Entry> entries = new();
    private readonly HashSet<MacAddress> running = new();
    private bool disposed;

    public ScanSchedule(TimeProvider time, Func<MacAddress, IPAddress, CancellationToken, Task> scan)
    {
        this.time = time;
        this.scan = scan;
    }

    /// <summary>IP를 부여할 때마다 부른다. 그 장비의 이전 일정은 취소하고 처음부터 시작한다.</summary>
    public void Start(MacAddress mac, IPAddress address)
    {
        var entry = new Entry(address);
        Entry? previous;
        lock (gate)
        {
            if (disposed) return;
            entries.Remove(mac, out previous);
            entries[mac] = entry;
            foreach (var seconds in Seconds)
                entry.Timers.Add(time.CreateTimer(_ => Tick(mac, entry), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan));
        }
        // 취소 통지가 호출자 코드를 바로 실행할 수 있어 잠금 밖에서 한다
        previous?.Stop();
    }

    public void Cancel(MacAddress mac)
    {
        Entry? entry;
        lock (gate) entries.Remove(mac, out entry);
        entry?.Stop();
    }

    public void Dispose()
    {
        Entry[] all;
        lock (gate)
        {
            disposed = true;
            all = [.. entries.Values];
            entries.Clear();
        }
        foreach (var entry in all) entry.Stop();
    }

    private void Tick(MacAddress mac, Entry entry)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(mac, out var current) || current != entry) return;
            entry.Due = true;
            if (!running.Add(mac)) return;
        }
        _ = RunAsync(mac);
    }

    private async Task RunAsync(MacAddress mac)
    {
        while (true)
        {
            IPAddress address;
            CancellationToken token;
            lock (gate)
            {
                // 다시 부여된 장비면 새 일정의 것을 이어서 실행한다
                if (!entries.TryGetValue(mac, out var entry) || !entry.Due)
                {
                    running.Remove(mac);
                    return;
                }
                entry.Due = false;
                (address, token) = (entry.Address, entry.Cancel.Token);
            }
            try { await scan(mac, address, token).ConfigureAwait(false); }
            catch (Exception) { /* 한 번의 실패가 다음 확인을 막지 않게 한다 */ }
        }
    }
}
