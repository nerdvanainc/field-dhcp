using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>UDP 1바이트를 보내 커널이 ARP를 하게 만들고 이웃 표(/proc/net/arp)에서 읽는다.</summary>
internal sealed class LinuxArpProbe(
    Func<string> readTable, Action<IPAddress> send, string device, TimeSpan wait, TimeSpan interval) : IArpProbe
{
    private const int CompleteFlag = 0x2; // ATF_COM
    private const int DiscardPort = 9;

    public async Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var start = TimeProvider.System.GetTimestamp();
        try
        {
            send(address);
            while (true)
            {
                if (Find(readTable(), address) is { } mac) return mac;
                if (TimeProvider.System.GetElapsedTime(start) >= wait) return null;
                await Task.Delay(interval, cancel).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("ARP lookup failed: {0}", e.Message);
            return null;
        }
    }

    /// <summary>열은 IP, HW type, Flags, MAC, Mask, Device.</summary>
    private MacAddress? Find(string table, IPAddress address)
    {
        var wanted = address.ToString();
        foreach (var line in table.Split('\n'))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 6 || f[0] != wanted || f[5] != device || !f[2].StartsWith("0x", StringComparison.Ordinal)) continue;
            if (int.TryParse(f[2].AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var flags)
                && (flags & CompleteFlag) != 0 && MacAddress.TryParse(f[3], out var mac) && mac.IsUnicastDevice)
                return mac;
        }
        return null;
    }

    public static void SendDatagram(IPAddress address, IPAddress source, string device)
    {
        using var socket = UdpSockets.Create(device);
        socket.Bind(new IPEndPoint(source, 0));
        socket.SendTo(new byte[1], new IPEndPoint(address, DiscardPort));
    }

    public void Dispose() { }
}
