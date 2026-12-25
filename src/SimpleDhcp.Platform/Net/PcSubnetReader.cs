namespace SimpleDhcp.Platform;

/// <summary>
/// PC의 모든 대역을 읽는다. 어댑터 하나를 읽지 못하면 앞서 읽은 값을 쓰고, 없으면 그 어댑터만 건너뛴다.
/// 목록을 읽지 못하면 예외다(겹치는 것이 없다고 보면 안 된다).
/// </summary>
internal sealed class PcSubnetReader(Func<IEnumerable<(string Id, Func<IEnumerable<PcSubnet>> Read)>> list)
{
    private readonly Lock _gate = new();
    private Dictionary<string, PcSubnet[]> _last = [];

    public IReadOnlyList<PcSubnet> Read()
    {
        lock (_gate)
        {
            var next = new Dictionary<string, PcSubnet[]>();
            foreach (var (id, read) in list())
            {
                try
                {
                    next[id] = [.. read()];
                }
                catch (Exception e)
                {
                    System.Diagnostics.Trace.TraceWarning("Cannot read an adapter: {0}", e.Message);
                    if (_last.TryGetValue(id, out var known)) next[id] = known;
                }
            }
            _last = next;
            return [.. next.Values.SelectMany(v => v)];
        }
    }
}
