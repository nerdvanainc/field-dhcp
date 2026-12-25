using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Arp;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Demo;

/// <summary>--demo의 고정 IP 장비 찾기. 주소는 문서용 대역이고 네트워크를 쓰지 않는다.</summary>
internal sealed partial class DemoControl
{
    /// <summary>서버 대역(192.0.2.0/24)과 다른 곳의 장비 하나와 같은 곳의 장비 하나.</summary>
    private static readonly (string Mac, string Address)[] StaticDevices =
        [("00:80:F4:12:34:56", "203.0.113.50"), ("00:1E:C0:7A:11:09", "192.0.2.60")];

    public event Action<string, StaticDevice>? StaticDeviceFound;
    public event Action<string, FindProgress>? FindProgressChanged;

    /// <summary>DHCP 장비가 없다. 요청이 없다는 진단 줄을 찍는다.</summary>
    public bool NoDevices { get; set; }
    /// <summary>훑기가 아무것도 찾지 못한다. 화면 캡처에 쓴다.</summary>
    public bool FindNothing { get; set; }
    /// <summary>있으면 셋째 대역에서 이것이 끝날 때까지 기다린다. 화면 캡처에 쓴다.</summary>
    public Task? FindPause { get; set; }

    public async Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
    {
        if (GetState(adapterId) != SessionState.Running || !StaticSubnets.TryParse(subnets, out _)) return false;
        var done = 0;
        try
        {
            foreach (var subnet in subnets)
            {
                FindProgressChanged?.Invoke(adapterId, new FindProgress(done + 1, subnets.Count, subnet, false));
                await Task.Delay(step, time, cancel);
                if (done == 0 && !FindNothing)
                    foreach (var (mac, address) in StaticDevices)
                        if (MacAddress.TryParse(mac, out var parsed))
                            StaticDeviceFound?.Invoke(adapterId, new StaticDevice(parsed, IPAddress.Parse(address)));
                if (done == 2 && FindPause is { } pause) await pause.WaitAsync(cancel);
                done++;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            FindProgressChanged?.Invoke(adapterId, new FindProgress(done, subnets.Count, null, true));
        }
    }

    public Task CancelFindAsync(string adapterId, CancellationToken cancel = default) => Task.CompletedTask;

    public async Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
    {
        await Task.Delay(step, time, cancel);
        var bytes = device.GetAddressBytes();
        bytes[3] = 250;
        Notice?.Invoke(adapterId, new SessionNotice(NoticeCodes.StaticAddressAdded,
            [$"{new IPAddress(bytes)}/{prefix}", device.ToString()]));
        return true;
    }
}
