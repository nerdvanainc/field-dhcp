using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Arp;

namespace SimpleDhcp.Platform;

/// <summary>
/// ARP를 직접 보내고 그 응답만 믿는다. 커널의 이웃 표에는 바뀌기 전 장비의 MAC이 남아 있을 수 있다.
/// </summary>
internal sealed class LinuxArpProbe(Func<IPacketSocket> open, MacAddress own, IPAddress source, TimeSpan wait) : IArpProbe
{
    private const int Attempts = 2, PollMs = 50;

    public Task<MacAddress?> ProbeAsync(IPAddress address, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // 훑기는 한꺼번에 많이 묻고 수신이 막히므로 스레드 풀을 쓰지 않는다
        return Task.Factory.StartNew(() =>
        {
            try
            {
                using var socket = open();
                return Ask(socket, ArpPacket.BuildRequest(own, source, address), address, own, Attempts, wait / Attempts, cancel);
            }
            catch (IOException e)
            {
                System.Diagnostics.Trace.TraceWarning("ARP lookup failed: {0}", e.Message);
                return null;
            }
        }, cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>요청을 보내고 대상 IP를 보낸 IP로 하는 다른 장비의 ARP를 기다린다. 없으면 다시 보낸다.</summary>
    internal static MacAddress? Ask(IPacketSocket socket, byte[] request, IPAddress target, MacAddress own,
        int attempts, TimeSpan each, CancellationToken cancel)
    {
        var buffer = new byte[2048];
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            socket.Send(request);
            var start = TimeProvider.System.GetTimestamp();
            while (TimeProvider.System.GetElapsedTime(start) < each)
            {
                cancel.ThrowIfCancellationRequested();
                var length = socket.Receive(buffer, PollMs);
                if (length > 0 && ArpPacket.TryParse(buffer.AsSpan(0, length), out var packet)
                    && packet!.SenderIp.Equals(target) && packet.SenderMac != own && packet.SenderMac.IsUnicastDevice)
                    return packet.SenderMac;
            }
        }
        return null;
    }

    public void Dispose() { }
}
