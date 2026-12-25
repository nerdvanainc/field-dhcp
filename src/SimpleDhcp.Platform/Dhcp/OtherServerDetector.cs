using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

internal sealed record ProbeDatagram(byte[] Data, IPAddress From, int InterfaceIndex);

internal interface IProbeSocket : IDisposable
{
    Task SendAsync(byte[] data, CancellationToken cancel);
    Task<ProbeDatagram> ReceiveAsync(CancellationToken cancel);
}

/// <summary>선택한 어댑터로 DISCOVER를 보내고 같은 xid의 OFFER를 기다린다. xid는 같은 망 검사에도 쓰여 부른 쪽이 정한다.</summary>
internal sealed class OtherServerDetector(Func<AdapterInfo, IProbeSocket> open, TimeSpan wait) : IOtherServerDetector
{
    private const byte OptServerId = 54, OptParameterList = 55;

    public async Task<OtherServerResult> FindAsync(AdapterInfo a, uint xid, CancellationToken c)
    {
        c.ThrowIfCancellationRequested();
        if (!a.IsUp) return Unknown("No link on the adapter");

        var discover = new DhcpMessage
        {
            Op = 1,
            Xid = xid,
            Flags = 0x8000, // 아직 주소가 없으므로 브로드캐스트로 답해 달라고 한다
            ClientMac = a.Mac,
            Type = DhcpMessageType.Discover,
        };
        discover.Options[OptParameterList] = [1, 3, 6];
        var packet = discover.ToBytes();

        try
        {
            using var socket = open(a);
            using var timeout = new CancellationTokenSource(wait);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(c, timeout.Token);
            await socket.SendAsync(packet, c).ConfigureAwait(false);
            // 한 번 잃어버릴 수 있어 1/3 지점에서 다시 보낸다
            var resend = ResendAsync(socket, packet, wait / 3, linked.Token);
            try
            {
                while (true)
                {
                    var received = await socket.ReceiveAsync(linked.Token).ConfigureAwait(false);
                    if (received.InterfaceIndex != a.Index || !DhcpMessage.TryParse(received.Data, out var reply)) continue;
                    if (reply!.Op != 2 || reply.Xid != discover.Xid || reply.Type != DhcpMessageType.Offer) continue;
                    var server = reply.Options.TryGetValue(OptServerId, out var id) && id.Length == 4 ? new IPAddress(id) : received.From;
                    return new(OtherServerStatus.Found, server, null);
                }
            }
            catch (OperationCanceledException) when (!c.IsCancellationRequested)
            {
                return new(OtherServerStatus.NotFound, null, null);
            }
            finally
            {
                await linked.CancelAsync().ConfigureAwait(false);
                await resend.ConfigureAwait(false);
            }
        }
        catch (SocketException e)
        {
            return Unknown($"Socket error: {e.SocketErrorCode}");
        }
        catch (IOException e)
        {
            return Unknown(e.Message);
        }
    }

    private static async Task ResendAsync(IProbeSocket socket, byte[] packet, TimeSpan after, CancellationToken cancel)
    {
        try
        {
            await Task.Delay(after, cancel).ConfigureAwait(false);
            await socket.SendAsync(packet, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    internal static OtherServerResult Unknown(string reason) => new(OtherServerStatus.Unknown, null, reason);
}

/// <summary>
/// Linux는 패킷 소켓으로 주고받는다. 주소가 없는 어댑터에서는 rp_filter가 OFFER를 버려 UDP 소켓이 받지 못한다.
/// 보낼 때도 출발지를 0.0.0.0으로 해야 한다. UDP 소켓은 다른 어댑터의 주소를 붙여, 같은 망의 우리 서버가 버린다.
/// </summary>
internal sealed class LinuxProbeSocket(IPacketSocket socket, MacAddress mac, int interfaceIndex) : IProbeSocket
{
    private const int PollMs = 100;

    public Task SendAsync(byte[] data, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        socket.Send(UdpFrame.BuildRequest(mac, data));
        return Task.CompletedTask;
    }

    public Task<ProbeDatagram> ReceiveAsync(CancellationToken cancel)
        => Task.Factory.StartNew(() =>
        {
            var buffer = new byte[4096];
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var length = socket.Receive(buffer, PollMs);
                if (length > 0 && UdpFrame.TryParseReply(buffer.AsSpan(0, length), out var from, out var payload))
                    return new ProbeDatagram(payload.ToArray(), from, interfaceIndex);
            }
        }, cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public void Dispose() => socket.Dispose();
}

/// <summary>68번 포트를 쓰는 실제 소켓. Windows의 DHCP 클라이언트 서비스와 함께 열 수 있게 주소를 공유한다.</summary>
internal sealed class UdpProbeSocket : IProbeSocket
{
    private readonly Socket _socket;
    private readonly IPEndPoint _to;
    private readonly byte[] _buffer = new byte[4096];

    public UdpProbeSocket(IPAddress listen, int port, IPEndPoint to, int interfaceIndex, string? device)
    {
        _to = to;
        _socket = UdpSockets.Create(device);
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            _socket.EnableBroadcast = true;
            _socket.Bind(new IPEndPoint(listen, port));
            UdpSockets.PinInterface(_socket, interfaceIndex);
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public int LocalPort => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    public async Task SendAsync(byte[] data, CancellationToken cancel)
        => await _socket.SendToAsync(data, SocketFlags.None, _to, cancel).ConfigureAwait(false);

    public async Task<ProbeDatagram> ReceiveAsync(CancellationToken cancel)
    {
        while (true)
        {
            try
            {
                var result = await _socket.ReceiveMessageFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancel)
                    .ConfigureAwait(false);
                return new(_buffer[..result.ReceivedBytes], ((IPEndPoint)result.RemoteEndPoint).Address,
                    result.PacketInformation.Interface);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
            {
            }
        }
    }

    public void Dispose() => _socket.Dispose();
}

/// <summary>
/// Windows 방화벽은 브로드캐스트에 대한 다른 주소의 응답을 막을 수 있다. 검사하는 동안만 68번을 연다.
/// </summary>
internal sealed class WindowsOtherServerDetector(IOtherServerDetector inner, ICommandRunner runner, string netsh, string program)
    : IOtherServerDetector
{
    public async Task<OtherServerResult> FindAsync(AdapterInfo a, uint xid, CancellationToken c)
    {
        var rule = new WindowsFirewallRule(runner, netsh, WindowsFirewall.RuleName(WindowsFirewall.ProbeRule, a.Id));
        var opened = true;
        try
        {
            try
            {
                await rule.AddAsync(["localport=68", $"program={program}", "profile=any", "enable=yes"], c).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                System.Diagnostics.Trace.TraceWarning("Cannot open the probe firewall rule: {0}", e.Message);
                opened = false;
            }
            var result = await inner.FindAsync(a, xid, c).ConfigureAwait(false);
            // 응답이 막혔을 수 있으면 "없음"이라고 하지 않는다
            return !opened && result.Status == OtherServerStatus.NotFound
                ? OtherServerDetector.Unknown("Firewall rule could not be added") : result;
        }
        finally
        {
            try
            {
                await rule.RemoveAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                // IFirewall.CloseAsync와 다음 검사에서 다시 지운다. 강제 종료분은 다음 실행의 정리가 지운다
                System.Diagnostics.Trace.TraceWarning("Cannot remove the probe firewall rule: {0}", e.Message);
            }
        }
    }
}
