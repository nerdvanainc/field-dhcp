using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace SimpleDhcp.Platform;

/// <param name="Port">운영에서는 123. 0이면 빈 포트(시험).</param>
/// <param name="DeviceName">Linux의 SO_BINDTODEVICE 대상.</param>
/// <param name="Pin">송신 어댑터 고정. 없는 인터페이스 번호로 거르기만 시험할 때 끈다.</param>
internal sealed record NtpTransportOptions(
    IPAddress ServerAddress, int Port, int InterfaceIndex, string? DeviceName, bool Pin = true);

/// <summary>
/// 어댑터 하나의 시간 서버 소켓. 서버 주소에만 묶고(클라이언트는 유니캐스트로 묻는다),
/// 선택한 어댑터로 들어온 것만 받는다. 고장은 예외로 끝내며 다시 여는 것은 세션이 한다.
/// </summary>
internal sealed class NtpTransport : INtpTransport
{
    private const int BufferSize = 1024;

    private readonly Socket _socket;
    private readonly int _interfaceIndex;
    private volatile bool _closed;

    public int LocalPort { get; }

    /// <summary>다른 프로그램이 포트를 쓰면 SocketException.</summary>
    public NtpTransport(NtpTransportOptions options)
    {
        _interfaceIndex = options.InterfaceIndex;
        _socket = UdpSockets.Create(options.DeviceName);
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            // 다른 프로그램과 나눠 쓰지 않는다. 쓰고 있으면 여기서 알 수 있어야 한다
            if (OperatingSystem.IsWindows()) _socket.ExclusiveAddressUse = true;
            _socket.Bind(new IPEndPoint(options.ServerAddress, options.Port));
            if (options.Pin) UdpSockets.PinInterface(_socket, options.InterfaceIndex);
            LocalPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public async IAsyncEnumerable<NtpDatagram> ReceiveAsync([EnumeratorCancellation] CancellationToken c)
    {
        var buffer = new byte[BufferSize];
        while (!_closed)
        {
            SocketReceiveMessageFromResult result;
            try
            {
                result = await _socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), c)
                    .ConfigureAwait(false);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue; // 너무 긴 자료나 ICMP 응답은 소켓 고장이 아니다
            }
            catch (Exception e) when (_closed && e is SocketException or ObjectDisposedException)
            {
                yield break;
            }
            if (result.PacketInformation.Interface != _interfaceIndex) continue;
            yield return new NtpDatagram(buffer[..result.ReceivedBytes], (IPEndPoint)result.RemoteEndPoint);
        }
    }

    public async Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c)
        => await _socket.SendToAsync(data, SocketFlags.None, to, c).ConfigureAwait(false);

    public ValueTask DisposeAsync()
    {
        _closed = true;
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
