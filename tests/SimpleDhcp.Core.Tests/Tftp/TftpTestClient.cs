using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Core.Tests.Tftp;

/// <summary>127.0.0.1의 임시 포트를 쓰는 시험용 장비. 69번 대신 HandleRequest를 직접 부른다.</summary>
internal sealed class TftpTestClient : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly byte[] _buffer = new byte[65536];
    private Task<SocketReceiveFromResult>? _pending;

    public TftpTestClient() => _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>마지막으로 받은 패킷을 보낸 곳(전송 포트).</summary>
    public IPEndPoint? Server { get; private set; }

    public byte[] Request(TftpServer server, string name, bool write = false, TftpMode mode = TftpMode.Octet, TftpOptions? options = null)
    {
        var bytes = new TftpRequest(write, name, mode, options ?? new()).ToBytes();
        server.HandleRequest(bytes, EndPoint);
        return bytes;
    }

    public void Send(TftpPacket packet) => _socket.SendTo(packet.ToBytes(), Server!);
    public void SendTo(TftpPacket packet, IPEndPoint target) => _socket.SendTo(packet.ToBytes(), target);
    public void Ack(int block) => Send(new TftpAck((ushort)block));
    public void Data(int block, byte[] payload) => Send(new TftpData((ushort)block, payload));

    private Task<SocketReceiveFromResult> Pending()
        => _pending ??= _socket.ReceiveFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));

    public async Task<TftpPacket> ReceiveAsync()
    {
        var result = await Pending().WaitAsync(Limit);
        _pending = null;
        Server = (IPEndPoint)result.RemoteEndPoint;
        Assert.True(TftpPacket.TryParse(_buffer.AsSpan(0, result.ReceivedBytes), out var packet));
        return packet!;
    }

    public async Task<T> ReceiveAsync<T>() where T : TftpPacket => Assert.IsType<T>(await ReceiveAsync());

    public async Task<byte[]> DataAsync(int block)
    {
        var data = await ReceiveAsync<TftpData>();
        Assert.Equal((ushort)block, data.Block);
        return data.Payload.ToArray();
    }

    public async Task AckAsync(int block) => Assert.Equal(new TftpAck((ushort)block), await ReceiveAsync<TftpAck>());

    /// <summary>가짜 시계를 조금씩 넘기며 다음 패킷을 기다린다. 흘러간 가짜 시간을 함께 돌려준다.</summary>
    public async Task<(TftpPacket Packet, TimeSpan Elapsed)> AdvanceUntilPacketAsync(FakeTimeProvider time, TimeSpan limit)
    {
        var step = TimeSpan.FromMilliseconds(100);
        var elapsed = TimeSpan.Zero;
        var receive = Pending();
        while (await Task.WhenAny(receive, Task.Delay(15)) != receive)
        {
            Assert.True(elapsed <= limit, "no packet");
            time.Advance(step);
            elapsed += step;
        }
        return (await ReceiveAsync(), elapsed);
    }

    /// <summary>지금까지 온 패킷이 없는지 잠깐 확인한다.</summary>
    public async Task AssertSilentAsync()
    {
        var receive = Pending();
        Assert.NotSame(receive, await Task.WhenAny(receive, Task.Delay(100)));
    }

    public void Dispose() => _socket.Dispose();
}

/// <summary>서버가 낸 이벤트를 모은다.</summary>
internal sealed class TftpEvents
{
    private readonly List<TftpTransferEvent> _items = [];
    private readonly SemaphoreSlim _added = new(0);

    public TftpEvents(TftpServer server) => server.TransferChanged += e =>
    {
        lock (_items) _items.Add(e);
        _added.Release();
    };

    public TftpTransferEvent[] All { get { lock (_items) return [.. _items]; } }

    public async Task<TftpTransferEvent> WaitAsync(Func<TftpTransferEvent, bool> match)
    {
        while (true)
        {
            if (All.FirstOrDefault(match) is { } found) return found;
            Assert.True(await _added.WaitAsync(TimeSpan.FromSeconds(10)), "no event");
        }
    }

    public Task<TftpTransferEvent> EndAsync()
        => WaitAsync(e => e.State is TftpTransferState.Completed or TftpTransferState.Failed);
}
