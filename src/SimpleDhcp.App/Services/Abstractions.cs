using System.Net;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.App.Services;

/// <summary>포트 확인. 데모와 시험은 네트워크를 쓰지 않는 것을 넣는다.</summary>
public interface IPortScan
{
    Task<IReadOnlyList<ServiceInfo>> ScanAsync(IPAddress address, IReadOnlyList<int> ports, int concurrency,
        IProgress<ScanProgress>? progress, Action<ServiceInfo>? found, CancellationToken cancel);
}

internal sealed class TcpPortScan : IPortScan
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    public Task<IReadOnlyList<ServiceInfo>> ScanAsync(IPAddress address, IReadOnlyList<int> ports, int concurrency,
        IProgress<ScanProgress>? progress, Action<ServiceInfo>? found, CancellationToken cancel)
        => new PortScanner(concurrency, ConnectTimeout).ScanAsync(address, ports, progress, found, cancel);
}
