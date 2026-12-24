using System.Text.Json;

namespace SimpleDhcp.Platform;

/// <summary>
/// 한 줄에 JSON 메시지 하나. 줄바꿈까지 64KB를 넘으면 더 읽지 않고 끊는다.
/// 읽기는 한 곳에서만 부르고, 쓰기는 여러 곳에서 불러도 된다.
/// </summary>
internal sealed class LineChannel(Stream stream)
{
    public const int MaxMessage = 64 * 1024;

    private readonly byte[] _buffer = new byte[MaxMessage];
    private readonly SemaphoreSlim _write = new(1, 1);
    private int _length;

    /// <summary>상대가 닫았으면 null.</summary>
    public async Task<IpcMessage?> ReadAsync(CancellationToken cancel)
    {
        var scanned = 0;
        while (true)
        {
            var found = _buffer.AsSpan(scanned, _length - scanned).IndexOf((byte)'\n');
            if (found >= 0)
            {
                var end = scanned + found;
                var message = Parse(_buffer.AsSpan(0, end));
                _length -= end + 1;
                _buffer.AsSpan(end + 1, _length).CopyTo(_buffer);
                return message;
            }
            scanned = _length;
            if (_length == _buffer.Length) throw new IpcProtocolException("Message is too long");
            var read = await stream.ReadAsync(_buffer.AsMemory(_length), cancel).ConfigureAwait(false);
            if (read == 0) return null;
            _length += read;
        }
    }

    public static byte[] Serialize(IpcMessage message)
        => JsonSerializer.SerializeToUtf8Bytes(message, IpcContext.Default.IpcMessage);

    public async Task WriteAsync(IpcMessage message, CancellationToken cancel)
    {
        var json = Serialize(message);
        if (json.Length >= MaxMessage) throw new IpcProtocolException("Message is too long");
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        await _write.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(line, cancel).ConfigureAwait(false);
            await stream.FlushAsync(cancel).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private static IpcMessage Parse(ReadOnlySpan<byte> line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, IpcContext.Default.IpcMessage)
                ?? throw new IpcProtocolException("Empty message");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            // 종류가 없는 메시지는 NotSupportedException이다
            throw new IpcProtocolException("Invalid message", e);
        }
    }
}
