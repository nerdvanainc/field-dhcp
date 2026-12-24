using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Core.Tftp;

/// <summary>
/// TFTP 전송을 맡는다. 69번은 듣지 않고, 권한 프로세스가 받은 첫 요청을 <see cref="HandleRequest"/>로 넘겨받는다.
/// 자료는 전송마다 새로 여는 포트에서 주고받는다.
/// </summary>
public sealed class TftpServer : IAsyncDisposable
{
    public const int MaxTransfers = 8, MaxRetries = 5;

    private readonly IPAddress _address;
    private readonly TftpFolder _folder;
    private readonly Func<IPAddress, bool> _isAllowed;
    private readonly TimeProvider _time;

    // 아래 상태는 _gate로 보호한다
    private readonly Lock _gate = new();
    private readonly Dictionary<IPEndPoint, TftpTransfer> _byRemote = [];
    private readonly HashSet<TftpTransfer> _running = [];
    private long _lastId;
    private bool _disposed;

    /// <param name="serverAddress">전송 포트를 열 주소.</param>
    /// <param name="isAllowed">요청을 받을 상대인지. 여러 스레드에서 부른다.</param>
    public TftpServer(IPAddress serverAddress, TftpFolder folder, Func<IPAddress, bool> isAllowed, TimeProvider time)
        => (_address, _folder, _isAllowed, _time) = (serverAddress, folder, isAllowed, time);

    /// <summary>장비가 PC로 올리는 것을 허용한다. 기본은 꺼짐.</summary>
    public bool AllowWrite { get; init; }

    /// <summary>이 시간 동안 새 블록이 오가지 않으면 끝낸다. timeout 옵션이 커도 적용한다.</summary>
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>작업 스레드에서 온다. 처리기의 예외는 무시한다.</summary>
    public event Action<TftpTransferEvent>? TransferChanged;

    /// <summary>69번으로 온 UDP 자료와 보낸 곳. 바로 돌아오고, 예외를 내지 않는다.</summary>
    public void HandleRequest(ReadOnlyMemory<byte> packet, IPEndPoint remote)
    {
        if (remote.AddressFamily != AddressFamily.InterNetwork || remote.Port == 0) return;
        if (!IsAllowed(remote.Address) || !TftpPacket.TryParse(packet.Span, out var parsed) || parsed is not TftpRequest request) return;

        var peer = new IPEndPoint(remote.Address, remote.Port);
        var raw = packet.ToArray();
        TftpTransfer transfer;
        lock (_gate)
        {
            if (_disposed) return;
            if (_byRemote.TryGetValue(peer, out var previous))
            {
                if (previous.RawRequest.AsSpan().SequenceEqual(raw)) return;
                // 장비가 같은 포트로 다른 것을 요청했으면 이전 전송은 이미 버린 것이다
                previous.Stop("replaced");
                _byRemote.Remove(peer);
            }
            transfer = new TftpTransfer(this, ++_lastId, request, raw, peer);
            var busy = _byRemote.Values.Count(t => !t.Done) >= MaxTransfers;
            if (!busy)
            {
                _byRemote[peer] = transfer;
                _running.Add(transfer);
                transfer.Task = Task.Run(transfer.RunAsync);
                return;
            }
        }
        transfer.RejectBusy();
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (_gate)
        {
            _disposed = true;
            foreach (var transfer in _running) transfer.Stop("stopped");
            tasks = _running.Select(t => t.Task).ToArray();
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    internal IPAddress Address => _address;
    internal TftpFolder Folder => _folder;
    internal TimeProvider Time => _time;

    internal bool IsAllowed(IPAddress address)
    {
        try { return _isAllowed(address); }
        catch (Exception) { return false; }
    }

    /// <summary>같은 요청이 다시 오면 새 전송으로 받는다.</summary>
    internal void Forget(TftpTransfer transfer)
    {
        lock (_gate)
            if (_byRemote.TryGetValue(transfer.Remote, out var current) && current == transfer) _byRemote.Remove(transfer.Remote);
    }

    /// <summary>작업이 끝났다. 그 전까지는 <see cref="DisposeAsync"/>가 기다린다.</summary>
    internal void Remove(TftpTransfer transfer)
    {
        Forget(transfer);
        lock (_gate) _running.Remove(transfer);
    }

    internal void Raise(TftpTransferEvent e)
    {
        try { TransferChanged?.Invoke(e); }
        catch (Exception) { }
    }
}
