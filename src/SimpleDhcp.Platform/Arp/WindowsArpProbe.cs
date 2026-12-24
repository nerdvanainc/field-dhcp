using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>
/// SendARP는 응답이 없으면 약 3초 막히고 끊을 수 없다. 전용 스레드에서 부르고 기다림만 끊는다.
/// 막힌 호출은 maxPending개까지만 둔다. 넘으면 확인하지 않고 null이다.
/// </summary>
internal sealed partial class WindowsArpProbe(Func<IPAddress, MacAddress?> resolve, int maxPending, TimeSpan wait) : IArpProbe
{
    private readonly Lock _gate = new();
    private readonly Dictionary<IPAddress, Task<MacAddress?>> _pending = [];
    private bool _disposed;

    public async Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Task<MacAddress?>? task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pending.TryGetValue(address, out task))
            {
                if (_pending.Count >= maxPending) return null;
                task = Start(address);
            }
        }
        try
        {
            return await task.WaitAsync(wait, cancel).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    // _gate 안에서 부른다
    private Task<MacAddress?> Start(IPAddress address)
    {
        var done = new TaskCompletionSource<MacAddress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[address] = done.Task;
        new Thread(() =>
        {
            MacAddress? result = null;
            try
            {
                result = resolve(address);
            }
            catch (Exception e)
            {
                // 전용 스레드의 예외는 프로세스를 죽인다
                System.Diagnostics.Trace.TraceWarning("ARP lookup failed: {0}", e.Message);
            }
            lock (_gate) _pending.Remove(address);
            done.SetResult(result);
        }) { IsBackground = true, Name = "arp-probe" }.Start();
        return done.Task;
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }

    [SupportedOSPlatform("windows")]
    public static MacAddress? SendArp(IPAddress address, IPAddress source)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;
        Span<byte> mac = stackalloc byte[8];
        uint length = (uint)mac.Length;
        // IPAddr은 네트워크 바이트 순서가 메모리에 그대로 놓인 32비트 값이다
        var code = SendARP(BitConverter.ToUInt32(address.GetAddressBytes()), BitConverter.ToUInt32(source.GetAddressBytes()),
            ref MemoryMarshal.GetReference(mac), ref length);
        return code == 0 && length == 6 ? MacAddress.FromBytes(mac[..6]) : null;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int SendARP(uint destIp, uint srcIp, ref byte macAddr, ref uint physicalAddrLen);
}
