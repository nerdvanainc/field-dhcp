using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <param name="ListenAddress">운영에서는 0.0.0.0. 시험은 루프백만 연다.</param>
/// <param name="ListenPort">운영에서는 67. 0이면 빈 포트.</param>
/// <param name="DeviceName">Linux의 SO_BINDTODEVICE 대상.</param>
/// <param name="Pin">송신 어댑터 고정. 없는 인터페이스 번호로 거르기만 시험할 때 끈다.</param>
internal sealed record DhcpTransportOptions(
    IPAddress ListenAddress, int ListenPort, IPAddress ServerAddress, int InterfaceIndex, string? DeviceName,
    IReadOnlySet<MacAddress> OwnMacs, bool Pin = true);

/// <summary>
/// 어댑터 하나의 송수신. 브로드캐스트는 나누어 쓰는 수신 소켓(<see cref="DhcpListeners"/>)에서 받고,
/// 송신 소켓(서버 주소:67)은 출발지를 고정한다. 서버 주소로 오는 유니캐스트(갱신)는 송신 소켓에 도착할 수도
/// 있으므로 둘 다 읽는다. 어느 쪽이든 선택한 어댑터로 들어온 것만 받는다.
/// </summary>
internal sealed class DhcpTransport : IDhcpTransport
{
    private const int Listen = 0, Send = 1;

    private readonly DhcpTransportOptions _options;
    private readonly DhcpListeners.Subscription _listen;
    private Socket? _send;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly DuplicateFilter _duplicates = new(TimeProvider.System);
    private readonly Channel<byte[]> _queue =
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private Task? _reader;

    public int LocalPort { get; }
    public event Action<uint>? RequestSeen;

    /// <summary>포트를 다른 프로그램이 쓰고 있으면 SocketException.</summary>
    /// <param name="listeners">같은 프로세스의 다른 어댑터와 나누어 쓰는 수신 소켓. null이면 혼자 쓴다.</param>
    public DhcpTransport(DhcpTransportOptions options, DhcpListeners? listeners = null)
    {
        _options = options;
        _listen = (listeners ?? new DhcpListeners()).Subscribe(options.ListenAddress, options.ListenPort, options.DeviceName,
            options.InterfaceIndex, data => Accept(Listen, data));
        LocalPort = _listen.Port;
        try
        {
            _send = Open();
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            // 링크가 없으면 추가한 주소가 아직 Tentative다. 쓸 수 있게 되면 읽기나 보내기가 연다
        }
        catch
        {
            _ = _listen.DisposeAsync();
            _closed.Dispose();
            throw;
        }
    }

    private Socket Open()
    {
        var socket = DhcpSockets.Open(_options.ServerAddress, LocalPort, _options.DeviceName);
        try
        {
            if (_options.Pin) UdpSockets.PinInterface(socket, _options.InterfaceIndex);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async IAsyncEnumerable<byte[]> ReceiveAsync([EnumeratorCancellation] CancellationToken c)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed.IsCancellationRequested, this);
            _listen.Start();
            var token = _closed.Token;
            _reader ??= Task.Run(() => DhcpSockets.ReadAsync(
                () => Current(),
                old => Reopen(old),
                (data, interfaceIndex) =>
                {
                    if (interfaceIndex == _options.InterfaceIndex) Accept(Send, data);
                },
                token));
        }
        await foreach (var data in _queue.Reader.ReadAllAsync(c).ConfigureAwait(false))
            yield return data;
    }

    private void Accept(int source, ReadOnlySpan<byte> data)
    {
        // 거르기 전에 알린다. 같은 망 검사는 PC 자신의 MAC으로 보낸 요청을 봐야 한다
        if (data.Length >= 8 && data[0] == 1)
        {
            try
            {
                RequestSeen?.Invoke(BinaryPrimitives.ReadUInt32BigEndian(data[4..]));
            }
            catch (Exception e)
            {
                System.Diagnostics.Trace.TraceError("Event handler failed: {0}", e);
            }
        }
        if (!PacketFilter.Accept(data, _options.OwnMacs)) return;
        var copy = data.ToArray();
        if (_duplicates.Add(source, copy)) _queue.Writer.TryWrite(copy);
    }

    private Socket Current() => _send ?? Reopen(null);

    /// <summary>old가 아직 현재 소켓일 때만 새로 연다. 송신과 수신이 함께 부를 수 있다.</summary>
    private Socket Reopen(Socket? old)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed.IsCancellationRequested, this);
            if (_send is { } current && current != old) return current;
            _send?.Dispose();
            _send = null;
            return _send = Open();
        }
    }

    public async Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c)
    {
        ObjectDisposedException.ThrowIf(_closed.IsCancellationRequested, this);
        var socket = Current();
        try
        {
            await socket.SendToAsync(data, SocketFlags.None, to, c).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // 주소가 빠졌다 다시 붙은 경우를 위해 한 번만 새 소켓으로 보낸다
            socket = Reopen(socket);
            await socket.SendToAsync(data, SocketFlags.None, to, c).ConfigureAwait(false);
        }
    }

    internal void BreakSocketsForTest()
    {
        _send?.Dispose();
        _listen.BreakSocketForTest();
    }

    public async ValueTask DisposeAsync()
    {
        Task? reader;
        lock (_gate)
        {
            if (_closed.IsCancellationRequested) return;
            _closed.Cancel();
            reader = _reader;
            _send?.Dispose();
        }
        if (reader is not null) await reader.ConfigureAwait(false);
        // 송신 소켓을 닫은 뒤에 놓아야 다음 검사가 우리 소켓에 걸리지 않는다
        await _listen.DisposeAsync().ConfigureAwait(false);
        _queue.Writer.TryComplete();
    }
}
