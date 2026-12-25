namespace SimpleDhcp.Core.Tftp;

// 파일의 LF를 줄바꿈으로 본다. 보내기: LF → CR LF, CR → CR NUL. 받기는 그 반대라 왕복하면 같은 바이트다.

/// <summary>파일을 읽으면서 netascii로 바꾼다. 한 글자가 두 바이트가 되어 블록 경계에 걸칠 수 있다.</summary>
internal sealed class NetAsciiReader(Stream source)
{
    private readonly byte[] _input = new byte[4096];
    private int _position, _length;
    private int _carry = -1;

    /// <summary>destination을 채운다. 덜 채우면 파일의 끝이다.</summary>
    public int Read(Span<byte> destination)
    {
        var written = 0;
        while (written < destination.Length)
        {
            if (_carry >= 0)
            {
                destination[written++] = (byte)_carry;
                _carry = -1;
                continue;
            }
            if (_position == _length)
            {
                (_position, _length) = (0, source.Read(_input));
                if (_length == 0) break;
            }
            var value = _input[_position++];
            if (value is (byte)'\n' or (byte)'\r')
            {
                destination[written++] = (byte)'\r';
                _carry = value == '\n' ? '\n' : 0;
            }
            else destination[written++] = value;
        }
        return written;
    }
}

/// <summary>받은 netascii를 되돌린다. 블록 끝의 CR은 다음 블록을 보고 정한다.</summary>
internal sealed class NetAsciiDecoder
{
    private bool _cr;

    public byte[] Decode(ReadOnlySpan<byte> data, bool last)
    {
        var result = new List<byte>(data.Length + 1);
        foreach (var value in data)
        {
            if (_cr)
            {
                _cr = false;
                if (value == '\n') { result.Add((byte)'\n'); continue; }
                result.Add((byte)'\r');
                if (value == 0) continue;
            }
            if (value == '\r') _cr = true;
            else result.Add(value);
        }
        if (last && _cr) result.Add((byte)'\r');
        return result.ToArray();
    }
}
