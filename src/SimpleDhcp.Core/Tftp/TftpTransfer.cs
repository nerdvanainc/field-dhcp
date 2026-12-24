using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.Core.Tftp;

/// <summary>전송 하나의 상태 기계. 한 작업에서만 진행하고, 밖에서는 <see cref="Stop"/>만 부른다.</summary>
internal sealed class TftpTransfer(TftpServer server, long id, TftpRequest request, byte[] rawRequest, IPEndPoint remote)
{
    private const int MaxNameShown = 200, MaxPeerMessage = 200, MaxDallyAcks = 5;
    private const ushort WireUndefined = 0, WireNotFound = 1, WireAccess = 2, WireDiskFull = 3, WireIllegal = 4,
        WireUnknownPort = 5, WireExists = 6;
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxDally = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _cancel = new();
    private readonly byte[] _buffer = new byte[65536];
    private readonly TimeProvider _time = server.Time;
    private readonly string _name = DeviceText.Clean(request.FileName, MaxNameShown);
    private readonly TimeSpan _interval = request.Options.Timeout is { } seconds ? TimeSpan.FromSeconds(seconds) : DefaultInterval;
    private Socket? _socket;
    private Task<SocketReceiveFromResult>? _pending;
    private volatile string? _stopReason;
    private volatile bool _done;
    private long _started, _sent, _advanced, _reported, _bytes;
    private long? _total;

    public byte[] RawRequest { get; } = rawRequest;
    public IPEndPoint Remote { get; } = remote;
    public Task Task { get; set; } = Task.CompletedTask;

    /// <summary>끝난 전송. 받기는 끝난 뒤에도 잠시 남지만 동시 전송 수에는 넣지 않는다.</summary>
    public bool Done => _done;

    public void Stop(string reason)
    {
        _stopReason = reason;
        // 이어지는 작업이 호출한 쪽의 lock 안에서 돌지 않게 비동기로 취소한다
        _ = _cancel.CancelAsync();
    }

    public void RejectBusy()
    {
        _started = _time.GetTimestamp();
        try
        {
            Open();
            Send(new TftpError(WireUndefined, "Too many transfers").ToBytes());
        }
        catch (SocketException) { }
        finally { _socket?.Dispose(); }
        Fail("busy");
    }

    public async Task RunAsync()
    {
        _started = _advanced = _time.GetTimestamp();
        try
        {
            Open();
            if (request.Mode == TftpMode.Unsupported) throw new Failure("unsupported-mode", WireIllegal, "Unsupported mode");
            await (request.IsWrite ? ReceiveFileAsync() : SendFileAsync()).ConfigureAwait(false);
        }
        catch (TftpFileException e)
        {
            var (code, text) = Wire(e.Code);
            Abort(e.Code, code, text);
        }
        catch (Failure e)
        {
            if (e.Wire is { } wire) Abort(e.Code, wire, e.Text, e.Args);
            else Fail(e.Code, e.Args);
        }
        catch (OperationCanceledException) when (_stopReason != null)
        {
            // 대신하는 전송은 같은 상대 포트를 쓰므로 ERROR를 보내면 그것까지 끊긴다
            if (_stopReason == "stopped" && !_done) Abort(_stopReason, WireUndefined, "Server stopped");
            else Fail(_stopReason);
        }
        catch (SocketException e)
        {
            Fail("network", e.SocketErrorCode.ToString());
        }
        catch (Exception)
        {
            Abort("io", WireUndefined, "Server error");
        }
        finally
        {
            _socket?.Dispose();
            // 소켓을 닫으면 남은 수신이 실패하므로 예외를 거둔다
            _ = _pending?.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            server.Remove(this);
        }
    }

    private async Task SendFileAsync()
    {
        using var file = server.Folder.OpenRead(request.FileName);
        var text = request.Mode == TftpMode.NetAscii ? new NetAsciiReader(file) : null;
        // netascii는 다 바꿔 보기 전에는 크기를 모른다
        _total = text == null ? file.Length : null;
        Report(TftpTransferState.Started);

        var blockSize = request.Options.BlockSize ?? TftpOptions.DefaultBlockSize;
        var options = request.Options with { TransferSize = request.Options.TransferSize == null ? null : _total };
        if (!options.IsEmpty)
            await ExchangeAsync(new TftpOptionAck(options).ToBytes(), p => p is TftpAck { Block: 0 }).ConfigureAwait(false);

        var chunk = new byte[blockSize];
        ushort block = 0;
        int length;
        do
        {
            length = text?.Read(chunk) ?? TftpFolder.Guard(() => file.ReadAtLeast(chunk, blockSize, throwOnEndOfStream: false));
            var expected = ++block;
            // 지난 블록의 ACK에는 아무것도 보내지 않는다(Sorcerer's Apprentice). 다시 보내기는 시간 초과 때만 한다
            await ExchangeAsync(new TftpData(expected, chunk.AsMemory(0, length)).ToBytes(),
                p => p is TftpAck ack && ack.Block == expected).ConfigureAwait(false);
            Advance(length);
        } while (length == blockSize);
        Complete();
    }

    private async Task ReceiveFileAsync()
    {
        if (!server.AllowWrite) throw new Failure("write-disabled", WireAccess, "Write is disabled");
        if (request.Options.TransferSize > server.Folder.MaxFileSize) throw new TftpFileException("too-large");

        using var upload = server.Folder.CreateUpload(request.FileName);
        var decoder = request.Mode == TftpMode.NetAscii ? new NetAsciiDecoder() : null;
        _total = request.Options.TransferSize;
        Report(TftpTransferState.Started);

        var blockSize = request.Options.BlockSize ?? TftpOptions.DefaultBlockSize;
        var reply = request.Options.IsEmpty ? new TftpAck(0).ToBytes() : new TftpOptionAck(request.Options).ToBytes();
        ushort expected = 1;
        var received = false;
        while (true)
        {
            var data = (TftpData)await ExchangeAsync(reply, p =>
            {
                if (p is not TftpData d) return false;
                if (d.Block == expected) return true;
                // 우리 ACK가 없어져 다시 온 자료에는 ACK만 다시 보낸다
                if (received && d.Block == (ushort)(expected - 1)) Send(reply);
                return false;
            }).ConfigureAwait(false);

            var length = data.Payload.Length;
            if (length > blockSize) throw new Failure("protocol", WireIllegal, "Block is too large");
            var last = length < blockSize;
            upload.Write(decoder == null ? data.Payload.Span : decoder.Decode(data.Payload.Span, last));
            reply = new TftpAck(expected).ToBytes();
            received = true;
            Advance(length);
            if (last)
            {
                // 이름 바꾸기가 실패하면 알릴 수 있게 마지막 ACK보다 먼저 한다
                upload.Commit();
                Send(reply);
                Complete();
                await DallyAsync(reply, expected).ConfigureAwait(false);
                return;
            }
            expected++;
        }
    }

    /// <summary>마지막 ACK가 없어졌으면 장비가 자료를 다시 보내므로 잠시 남아 답한다.</summary>
    private async Task DallyAsync(byte[] ack, ushort block)
    {
        var wait = _interval * 3 < MaxDally ? _interval * 3 : MaxDally;
        for (var count = 0; count < MaxDallyAcks;)
        {
            var packet = await ReceiveAsync(wait).ConfigureAwait(false);
            if (packet is null or TftpError) return;
            if (packet is TftpData data && data.Block == block)
            {
                Send(ack);
                count++;
            }
        }
    }

    /// <summary>packet을 보내고 accept가 받아들이는 답을 기다린다. 답이 없으면 다시 보낸다.</summary>
    private async Task<TftpPacket> ExchangeAsync(byte[] packet, Func<TftpPacket, bool> accept)
    {
        Send(packet);
        for (var retries = 0; ;)
        {
            var reply = await ReceiveAsync(_interval).ConfigureAwait(false);
            if (_time.GetElapsedTime(_advanced) >= server.IdleLimit)
                throw new Failure("stalled", WireUndefined, "Transfer stalled");
            switch (reply)
            {
                case null:
                    // 시간 초과는 전체 제한 때문에 짧게 끝났을 수도 있다
                    if (_time.GetElapsedTime(_sent) < _interval) continue;
                    if (retries++ == TftpServer.MaxRetries) throw new Failure("timeout", WireUndefined, "Timed out");
                    Send(packet);
                    break;
                case TftpError error:
                    throw new Failure("peer-error", args:
                        [error.Code.ToString(CultureInfo.InvariantCulture), DeviceText.Clean(error.Message, MaxPeerMessage)]);
                default:
                    if (accept(reply)) return reply;
                    break;
            }
        }
    }

    /// <summary>
    /// 마지막으로 보낸 때부터 wait가 지나면 null. 전송 중에는 전체 제한이 먼저 오면 그때 null.
    /// 상대의 포트에서 온 해석되는 패킷만 돌려준다.
    /// </summary>
    private async Task<TftpPacket?> ReceiveAsync(TimeSpan wait)
    {
        while (true)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            var remaining = wait - _time.GetElapsedTime(_sent);
            if (!_done)
            {
                var idle = server.IdleLimit - _time.GetElapsedTime(_advanced);
                if (idle < remaining) remaining = idle;
            }
            if (remaining <= TimeSpan.Zero) return null;

            _pending ??= _socket!.ReceiveFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
            SocketReceiveFromResult result;
            try
            {
                result = await _pending.WaitAsync(remaining, _time, _cancel.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return null;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                // Windows는 상대의 ICMP 거절을 수신 오류로 알린다
                _pending = null;
                continue;
            }
            _pending = null;

            var from = (IPEndPoint)result.RemoteEndPoint;
            var parsed = TftpPacket.TryParse(_buffer.AsSpan(0, result.ReceivedBytes), out var packet);
            if (from.Equals(Remote))
            {
                if (parsed) return packet;
            }
            // ERROR에 ERROR로 답하면 끝없이 오갈 수 있다
            else if (packet is not TftpError && (from.Address.Equals(Remote.Address) || server.IsAllowed(from.Address)))
            {
                TrySend(new TftpError(WireUnknownPort, "Unknown transfer ID").ToBytes(), from);
            }
        }
    }

    private void Open()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(server.Address, 0));
    }

    private void Send(byte[] packet)
    {
        _sent = _time.GetTimestamp();
        _socket!.SendTo(packet, Remote);
    }

    private void TrySend(byte[] packet, IPEndPoint target)
    {
        try { _socket?.SendTo(packet, target); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private void Advance(int length)
    {
        _bytes += length;
        _advanced = _time.GetTimestamp();
        if (_time.GetElapsedTime(_reported) >= ProgressInterval) Report(TftpTransferState.Progress);
    }

    private void Complete()
    {
        _done = true;
        Report(TftpTransferState.Completed);
    }

    private void Abort(string code, ushort wire, string text, params string[] args)
    {
        if (_done) return;
        // 장비가 답을 받은 뒤 곧바로 다시 요청해도 새 전송으로 받게 먼저 지운다
        server.Forget(this);
        TrySend(new TftpError(wire, text).ToBytes(), Remote);
        Fail(code, args);
    }

    private void Fail(string code, params string[] args)
    {
        if (_done) return;
        _done = true;
        Report(TftpTransferState.Failed, code, args);
    }

    private void Report(TftpTransferState state, string? code = null, string[]? args = null)
    {
        _reported = _time.GetTimestamp();
        server.Raise(new TftpTransferEvent(id, state, Remote, request.IsWrite, _name, _bytes, _total,
            _time.GetElapsedTime(_started, _reported), code, args ?? []));
    }

    private static (ushort, string) Wire(string code) => code switch
    {
        "not-found" => (WireNotFound, "File not found"),
        "exists" => (WireExists, "File already exists"),
        "access-denied" or "file-name" or "not-a-file" => (WireAccess, "Access violation"),
        "disk-full" => (WireDiskFull, "Disk full"),
        "too-large" => (WireDiskFull, "File is too large"),
        _ => (WireUndefined, "File error"),
    };

    /// <summary>전송을 끝내는 이유. Wire가 null이면 상대에게 알리지 않는다.</summary>
    private sealed class Failure(string code, ushort? wire = null, string text = "", string[]? args = null) : Exception(code)
    {
        public string Code { get; } = code;
        public ushort? Wire { get; } = wire;
        public string Text { get; } = text;
        public string[] Args { get; } = args ?? [];
    }
}
