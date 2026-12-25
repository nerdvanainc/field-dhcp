using System.Net;
using System.Runtime.CompilerServices;

namespace SimpleDhcp.Platform;

/// <summary>69번으로 온 것 하나. 화면 프로세스에 그대로 넘긴다.</summary>
public sealed record TftpDatagram(byte[] Data, IPEndPoint From);

/// <summary>어댑터 하나의 69번 수신. 권한 프로세스는 답하지 않으므로 보내기는 없다.</summary>
public interface ITftpListener : IAsyncDisposable
{
    /// <summary>선택한 어댑터로 들어온 것만 돌려준다. 한 번만 부른다. 소켓이 고장 나면 예외로 끝난다.</summary>
    IAsyncEnumerable<TftpDatagram> ReceiveAsync(CancellationToken c);
}

/// <summary>소켓을 묶고 거르는 방법은 시간 서버와 같아 <see cref="NtpTransport"/>를 그대로 쓴다.</summary>
internal sealed class TftpListener(NtpTransportOptions options) : ITftpListener
{
    private readonly NtpTransport _socket = new(options);

    public int LocalPort => _socket.LocalPort;

    public async IAsyncEnumerable<TftpDatagram> ReceiveAsync([EnumeratorCancellation] CancellationToken c)
    {
        await foreach (var data in _socket.ReceiveAsync(c).ConfigureAwait(false))
            yield return new TftpDatagram(data.Data, data.From);
    }

    public ValueTask DisposeAsync() => _socket.DisposeAsync();
}
