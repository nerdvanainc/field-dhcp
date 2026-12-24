using System.Net;
using System.Net.NetworkInformation;
using SimpleDhcp.Core;
using PingReply = SimpleDhcp.Core.PingReply;
using SystemPing = System.Net.NetworkInformation.Ping;

namespace SimpleDhcp.Platform;

/// <summary>ICMP PING 한 번. 오류 코드는 "timeout", "unreachable", "ttl", "failed", "error".</summary>
internal sealed class SystemPinger : IPinger
{
    public async Task<PingReply> SendAsync(IPAddress address, int timeoutMs, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        try
        {
            using var ping = new SystemPing();
            // 페이로드를 지정하지 않는다. 권한 없는 Linux는 사용자 페이로드를 거부한다
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(timeoutMs),
                buffer: null, options: null, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            return reply.Status == IPStatus.Success
                ? new PingReply(reply.RoundtripTime, null)
                : new PingReply(null, ErrorCode(reply.Status));
        }
        catch (Exception e) when (e is PingException or PlatformNotSupportedException)
        {
            cancel.ThrowIfCancellationRequested();
            return new PingReply(null, "error");
        }
    }

    internal static string ErrorCode(IPStatus status) => status switch
    {
        IPStatus.TimedOut => "timeout",
        IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable or IPStatus.DestinationUnreachable
            or IPStatus.DestinationPortUnreachable or IPStatus.DestinationProhibited => "unreachable",
        IPStatus.TtlExpired or IPStatus.TimeExceeded => "ttl",
        _ => "failed",
    };
}
