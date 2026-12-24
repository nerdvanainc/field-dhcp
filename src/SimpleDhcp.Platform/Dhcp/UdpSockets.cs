using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SimpleDhcp.Platform;

/// <summary>DHCP용 UDP 소켓의 공통 설정.</summary>
internal static class UdpSockets
{
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int IpUnicastIf = 31;
    private const int SolSocket = 1, SoBindToDevice = 25; // Linux 값

    public static Socket Create(string? device)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // 상대가 ICMP "port unreachable"을 보내면 다음 수신이 ConnectionReset으로 실패하는 것을 끈다
            if (OperatingSystem.IsWindows()) socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            if (device is not null && OperatingSystem.IsLinux())
                socket.SetRawSocketOption(SolSocket, SoBindToDevice, Encoding.ASCII.GetBytes(device));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Windows에서 브로드캐스트가 나갈 어댑터를 고정한다.</summary>
    public static void PinInterface(Socket socket, int interfaceIndex)
    {
        if (!OperatingSystem.IsWindows()) return;
        // IPv4의 IP_UNICAST_IF 값은 네트워크 바이트 순서의 인터페이스 번호다
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(value, interfaceIndex);
        socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIf, BitConverter.ToInt32(value));
    }
}
