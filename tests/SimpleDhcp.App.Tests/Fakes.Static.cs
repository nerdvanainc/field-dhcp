using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Tests;

/// <summary>고정 IP 장비 찾기를 흉내 낸다.</summary>
internal sealed partial class FakeControl
{
    public event Action<string, StaticDevice>? StaticDeviceFound;
    public event Action<string, FindProgress>? FindProgressChanged;

    public void Hear(string id, MacAddress mac, string ip)
        => StaticDeviceFound?.Invoke(id, new StaticDevice(mac, IPAddress.Parse(ip)));
    public void Progress(string id, int index, int total, string? subnet)
        => FindProgressChanged?.Invoke(id, new FindProgress(index, total, subnet, subnet is null));

    public readonly List<(string Id, IReadOnlyList<string> Subnets, CancellationToken Cancel)> Finds = [];
    public readonly List<(string Id, IPAddress Device, int Prefix)> Connects = [];
    /// <summary>훑기 요청마다 차례로 쓰는 동작. 없으면 바로 성공한다.</summary>
    public readonly Queue<Func<string, CancellationToken, Task<bool>>> OnFind = new();
    /// <summary>[연결] 요청마다 차례로 쓰는 동작. 없으면 대역의 .250을 넣고 성공한다.</summary>
    public readonly Queue<Func<string, IPAddress, int, Task<bool>>> OnConnect = new();

    public Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
    {
        lock (Finds) Finds.Add((adapterId, subnets, cancel));
        return OnFind.Count > 0 ? OnFind.Dequeue()(adapterId, cancel) : Task.FromResult(true);
    }

    public Task CancelFindAsync(string adapterId, CancellationToken cancel = default) => Task.CompletedTask;

    public Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
    {
        Connects.Add((adapterId, device, prefix));
        if (OnConnect.Count > 0) return OnConnect.Dequeue()(adapterId, device, prefix);
        var bytes = device.GetAddressBytes();
        bytes[3] = 250;
        TellOn(adapterId, NoticeCodes.StaticAddressAdded, $"{new IPAddress(bytes)}/{prefix}", device.ToString());
        return Task.FromResult(true);
    }
}
