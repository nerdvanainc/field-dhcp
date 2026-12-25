using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Arp;

namespace SimpleDhcp.Platform;

/// <summary>인터페이스 하나에 묶은 AF_PACKET(ETH_P_ARP) 소켓. root가 필요하다.</summary>
internal sealed partial class LinuxArpSocket : IDisposable
{
    private const int AfPacket = 17, SockRaw = 3, SockCloExec = 0x80000, MsgDontWait = 0x40;
    private const ushort EtherArp = 0x0806;
    private const short PollIn = 1;
    private const int Interrupted = 4, Again = 11, NetworkDown = 100;

    private readonly int _fd;

    [SupportedOSPlatform("linux")]
    private LinuxArpSocket(int fd) => _fd = fd;

    /// <summary>struct sockaddr_ll. 프로토콜은 네트워크 바이트 순서다.</summary>
    public static byte[] Address(int interfaceIndex)
    {
        var address = new byte[20];
        BitConverter.TryWriteBytes(address, (ushort)AfPacket);
        BinaryPrimitives.WriteUInt16BigEndian(address.AsSpan(2), EtherArp);
        BitConverter.TryWriteBytes(address.AsSpan(4), interfaceIndex);
        return address;
    }

    [SupportedOSPlatform("linux")]
    public static LinuxArpSocket Open(string device)
    {
        var index = if_nametoindex(device);
        if (index == 0) throw new IOException("Network device not found");
        // 프로토콜 0으로 열고 묶을 때 정해야 다른 인터페이스의 것이 섞이지 않는다
        var fd = socket(AfPacket, SockRaw | SockCloExec, 0);
        if (fd < 0) throw Failed("socket");
        var address = Address((int)index);
        if (bind(fd, address, address.Length) != 0)
        {
            var error = Failed("bind");
            _ = close(fd);
            throw error;
        }
        return new LinuxArpSocket(fd);
    }

    private static IOException Failed(string what) => new($"{what} failed with errno {Marshal.GetLastPInvokeError()}");

    /// <summary>받은 것이 없으면 0.</summary>
    [SupportedOSPlatform("linux")]
    public int Receive(byte[] buffer, int timeoutMs)
    {
        var poll = new PollFd { Fd = _fd, Events = PollIn };
        var ready = Poll(ref poll, 1, timeoutMs);
        if (ready == 0) return 0;
        if (ready > 0)
        {
            var length = (int)recv(_fd, buffer, (nuint)buffer.Length, MsgDontWait);
            if (length >= 0) return length;
        }
        // 링크가 내려갈 때 한 번 알리는 오류다. 올라오면 이어서 받는다
        return Marshal.GetLastPInvokeError() is Interrupted or Again or NetworkDown ? 0 : throw Failed("recv");
    }

    /// <summary>bind에서 정한 인터페이스로 이더넷 프레임을 보낸다.</summary>
    [SupportedOSPlatform("linux")]
    public void Send(byte[] frame)
    {
        if (send(_fd, frame, (nuint)frame.Length, 0) != frame.Length) throw Failed("send");
    }

    public void Dispose()
    {
        if (OperatingSystem.IsLinux()) _ = close(_fd);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events, Revents;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socket(int domain, int type, int protocol);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int bind(int fd, byte[] address, int length);
    [LibraryImport("libc", SetLastError = true)]
    private static partial nint recv(int fd, byte[] buffer, nuint length, int flags);
    [LibraryImport("libc", SetLastError = true)]
    private static partial nint send(int fd, byte[] buffer, nuint length, int flags);
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollFd fds, nuint count, int timeoutMs);
    [LibraryImport("libc")]
    private static partial int close(int fd);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint if_nametoindex(string name);
}

[SupportedOSPlatform("linux")]
internal sealed class LinuxArpListener : IArpListener
{
    private const int PollMs = 200;
    private readonly LinuxArpSocket _socket;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _reader;

    public LinuxArpListener(string device)
    {
        _socket = LinuxArpSocket.Open(device);
        _reader = Task.Factory.StartNew(Read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Read()
    {
        var buffer = new byte[2048];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var length = _socket.Receive(buffer, PollMs);
                if (length > 0) _frames.Writer.TryWrite(buffer[..length]);
            }
            _frames.Writer.TryComplete();
        }
        catch (Exception e)
        {
            _frames.Writer.TryComplete(e);
        }
    }

    public IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c) => _frames.Reader.ReadAllAsync(c);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _reader.ConfigureAwait(false);
        _socket.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    /// 후보 주소를 다른 장비가 쓰는지 충돌 확인 요청(보낸 IP 0.0.0.0)을 세 번 보내 본다. 주소를 넣기 전과 뒤에 쓴다.
    /// </summary>
    public static Task<bool> IsAddressInUseAsync(AdapterInfo adapter, IPAddress address, CancellationToken cancel)
        => Task.Run(() =>
        {
            using var socket = LinuxArpSocket.Open(adapter.Id);
            var probe = ArpPacket.BuildProbe(adapter.Mac, address);
            var buffer = new byte[2048];
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                socket.Send(probe);
                var start = TimeProvider.System.GetTimestamp();
                while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromMilliseconds(PollMs))
                {
                    var length = socket.Receive(buffer, 50);
                    if (length > 0 && ArpPacket.TryParse(buffer.AsSpan(0, length), out var packet)
                        && packet!.SenderIp.Equals(address) && packet.SenderMac != adapter.Mac) return true;
                }
            }
            return false;
        }, cancel);
}
