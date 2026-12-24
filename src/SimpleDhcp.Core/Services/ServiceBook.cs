namespace SimpleDhcp.Core.Services;

/// <summary>
/// 장비 하나에서 찾은 서비스 목록. 링크가 끊긴 순간의 스캔은 "열린 포트 없음"이 되므로
/// 자동 스캔에서는 연속 두 번 보이지 않은 것만 지운다. link-down에서 끝난 결과는 호출자가 버린다.
/// 한 스레드(화면)에서만 쓴다.
/// </summary>
public sealed class ServiceBook
{
    private const int MissLimit = 2;

    private readonly SortedDictionary<int, (ServiceInfo Info, int Misses)> _ports = [];

    /// <summary>포트 순.</summary>
    public IReadOnlyList<ServiceInfo> Services => _ports.Values.Select(v => v.Info).ToList();

    /// <summary>확인한 포트(scanned) 밖의 서비스는 건드리지 않는다.</summary>
    public void ApplyAuto(IReadOnlyList<int> scanned, IReadOnlyList<ServiceInfo> found) => Apply(scanned, found, MissLimit);

    /// <summary>사용자가 직접 다시 확인한 결과는 바로 반영한다.</summary>
    public void ApplyUser(IReadOnlyList<int> scanned, IReadOnlyList<ServiceInfo> found) => Apply(scanned, found, 1);

    private void Apply(IReadOnlyList<int> scanned, IReadOnlyList<ServiceInfo> found, int limit)
    {
        var seen = found.Select(f => f.Port).ToHashSet();
        foreach (var port in scanned)
        {
            if (seen.Contains(port) || !_ports.TryGetValue(port, out var old)) continue;
            if (old.Misses + 1 >= limit) _ports.Remove(port);
            else _ports[port] = (old.Info, old.Misses + 1);
        }
        foreach (var service in found) Add(service);
    }

    public void Add(ServiceInfo service) => _ports[service.Port] = (service, 0);

    public void Clear() => _ports.Clear();
}
