using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Platform;

internal delegate void InterfaceDatagramHandler(ReadOnlySpan<byte> data, int interfaceIndex);

/// <summary>DHCP 서버 소켓(수신, 송신)의 공통 설정과 읽기 루프.</summary>
internal static class DhcpSockets
{
    private const int BufferSize = 4096, ErrorsBeforeReopen = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200), AddressWait = TimeSpan.FromSeconds(1);

    public static Socket Open(IPAddress address, int port, string? device)
    {
        var socket = UdpSockets.Create(device);
        try
        {
            // 루프백 시험처럼 두 주소가 같으면 공유가 필요하고, 운영에서도 와일드카드와 겹치므로 필요하다
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.EnableBroadcast = true;
            socket.Bind(new IPEndPoint(address, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 취소될 때까지 읽는다. socket은 지금의 소켓을 돌려주며(없으면 열고), reopen은 고장 난 것을 새로 연다.
    /// </summary>
    public static async Task ReadAsync(
        Func<Socket> socket, Action<Socket?> reopen, InterfaceDatagramHandler handler, CancellationToken token)
    {
        var buffer = new byte[BufferSize];
        var errors = 0;
        while (!token.IsCancellationRequested)
        {
            Socket? current = null;
            try
            {
                current = socket();
                var from = new IPEndPoint(IPAddress.Any, 0);
                var result = await current.ReceiveMessageFromAsync(buffer, SocketFlags.None, from, token).ConfigureAwait(false);
                errors = 0;
                handler(buffer.AsSpan(0, result.ReceivedBytes), result.PacketInformation.Interface);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException e) when (current is null && e.SocketErrorCode == SocketError.AddressNotAvailable)
            {
                try { await Task.Delay(AddressWait, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                // 잘린 자료나 ICMP 응답은 소켓 고장이 아니다
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested) return;
                System.Diagnostics.Trace.TraceWarning("DHCP receive failed: {0}", e.Message);
                // 링크가 끊긴 동안 헛돌지 않게 쉬고, 되풀이되면 소켓을 새로 연다
                try { await Task.Delay(RetryDelay, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (e is ObjectDisposedException || ++errors >= ErrorsBeforeReopen)
                {
                    errors = 0;
                    try { reopen(current); }
                    catch (Exception x) when (x is SocketException or ObjectDisposedException)
                    {
                        System.Diagnostics.Trace.TraceWarning("DHCP socket reopen failed: {0}", x.Message);
                    }
                }
            }
        }
    }
}
