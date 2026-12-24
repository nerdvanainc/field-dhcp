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
/// 수신 소켓(0.0.0.0:67)은 브로드캐스트를 받고, 송신 소켓(서버 주소:67)은 출발지를 고정한다.
/// 서버 주소로 오는 유니캐스트(갱신)는 송신 소켓에 도착하므로 둘 다 읽는다.
/// </summary>
internal sealed class DhcpTransport : IDhcpTransport
{
    private const int Listen = 0, Send = 1, BufferSize = 4096, ErrorsBeforeReopen = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200), AddressWait = TimeSpan.FromSeconds(1);

    private readonly DhcpTransportOptions _options;
    private readonly Socket?[] _sockets = new Socket?[2];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly DuplicateFilter _duplicates = new(TimeProvider.System);
    private readonly Channel<byte[]> _queue =
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private Task[]? _readers;

    public int LocalPort { get; private set; }

    /// <summary>포트를 다른 프로그램이 쓰고 있으면 SocketException.</summary>
    public DhcpTransport(DhcpTransportOptions options)
    {
        _options = options;
        LocalPort = options.ListenPort;
        try
        {
            if (LocalPort != 0) CheckFree();
            _sockets[Listen] = Open(Listen);
            LocalPort = ((IPEndPoint)_sockets[Listen]!.LocalEndPoint!).Port;
            try
            {
                _sockets[Send] = Open(Send);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable)
            {
                // 링크가 없으면 추가한 주소가 아직 Tentative다. 쓸 수 있게 되면 읽기나 보내기가 연다
            }
        }
        catch
        {
            foreach (var s in _sockets) s?.Dispose();
            _closed.Dispose();
            throw;
        }
    }

    // 아래에서 주소 공유를 켜므로, 다른 DHCP 서버가 있는지는 공유 없이 열어 보아 확인한다
    private void CheckFree()
    {
        using var probe = UdpSockets.Create(_options.DeviceName);
        if (OperatingSystem.IsWindows()) probe.ExclusiveAddressUse = true;
        probe.Bind(new IPEndPoint(_options.ListenAddress, LocalPort));
    }

    private Socket Open(int kind)
    {
        var socket = UdpSockets.Create(_options.DeviceName);
        try
        {
            var address = kind == Listen ? _options.ListenAddress : _options.ServerAddress;
            // 루프백 시험처럼 두 주소가 같으면 공유가 필요하고, 운영에서도 와일드카드와 겹치므로 필요하다
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.EnableBroadcast = true;
            socket.Bind(new IPEndPoint(address, LocalPort));
            if (kind == Send && _options.Pin) UdpSockets.PinInterface(socket, _options.InterfaceIndex);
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
            _readers ??= [Task.Run(() => ReadAsync(Listen)), Task.Run(() => ReadAsync(Send))];
        }
        await foreach (var data in _queue.Reader.ReadAllAsync(c).ConfigureAwait(false))
            yield return data;
    }

    private async Task ReadAsync(int kind)
    {
        var buffer = new byte[BufferSize];
        var errors = 0;
        var token = _closed.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var socket = _sockets[kind] ?? Reopen(kind, null);
                var from = new IPEndPoint(IPAddress.Any, 0);
                var result = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, from, token).ConfigureAwait(false);
                errors = 0;
                if (result.PacketInformation.Interface != _options.InterfaceIndex) continue;
                var data = buffer.AsSpan(0, result.ReceivedBytes);
                if (!PacketFilter.Accept(data, _options.OwnMacs)) continue;
                var copy = data.ToArray();
                if (_duplicates.Add(kind, copy)) _queue.Writer.TryWrite(copy);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException e) when (_sockets[kind] is null && e.SocketErrorCode == SocketError.AddressNotAvailable)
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
                    try { Reopen(kind, _sockets[kind]); }
                    catch (Exception x) when (x is SocketException or ObjectDisposedException)
                    {
                        System.Diagnostics.Trace.TraceWarning("DHCP socket reopen failed: {0}", x.Message);
                    }
                }
            }
        }
    }

    /// <summary>old가 아직 현재 소켓일 때만 새로 연다. 송신과 수신이 함께 부를 수 있다.</summary>
    private Socket Reopen(int kind, Socket? old)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed.IsCancellationRequested, this);
            if (_sockets[kind] is { } current && current != old) return current;
            _sockets[kind]?.Dispose();
            _sockets[kind] = null;
            return _sockets[kind] = Open(kind);
        }
    }

    public async Task SendAsync(byte[] data, IPEndPoint to, CancellationToken c)
    {
        ObjectDisposedException.ThrowIf(_closed.IsCancellationRequested, this);
        var socket = _sockets[Send] ?? Reopen(Send, null);
        try
        {
            await socket.SendToAsync(data, SocketFlags.None, to, c).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // 주소가 빠졌다 다시 붙은 경우를 위해 한 번만 새 소켓으로 보낸다
            socket = Reopen(Send, socket);
            await socket.SendToAsync(data, SocketFlags.None, to, c).ConfigureAwait(false);
        }
    }

    internal void BreakSocketsForTest()
    {
        foreach (var s in _sockets) s?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Task[]? readers;
        lock (_gate)
        {
            if (_closed.IsCancellationRequested) return;
            _closed.Cancel();
            readers = _readers;
            foreach (var s in _sockets) s?.Dispose();
        }
        if (readers is not null) await Task.WhenAll(readers).ConfigureAwait(false);
        _queue.Writer.TryComplete();
    }
}
