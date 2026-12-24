using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SimpleDhcp.Core.Tftp;

/// <summary>Unsupported는 mail 같은 방식이다. 조용히 버리지 않고 오류로 답할 수 있게 남긴다.</summary>
public enum TftpMode { Octet, NetAscii, Unsupported }

/// <summary>다루는 옵션만 담는다(RFC 2348, 2349). 없거나 쓸 수 없는 값이면 null.</summary>
public sealed record TftpOptions(int? BlockSize = null, long? TransferSize = null, int? Timeout = null)
{
    /// <summary>이더넷 MTU 1500에서 IP가 조각나지 않는 크기까지만 받는다.</summary>
    public const int DefaultBlockSize = 512, MinBlockSize = 8, MaxBlockSize = 1428;

    public bool IsEmpty => BlockSize is null && TransferSize is null && Timeout is null;
}

/// <summary>TFTP 메시지(RFC 1350, 2347).</summary>
public abstract record TftpPacket
{
    private protected const ushort OpRead = 1, OpWrite = 2, OpData = 3, OpAck = 4, OpError = 5, OpOptionAck = 6;

    public abstract byte[] ToBytes();

    /// <summary>네트워크에서 온 자료라 어떤 입력에도 예외를 내지 않는다.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out TftpPacket? packet)
    {
        packet = null;
        if (data.Length < 2) return false;
        var opcode = BinaryPrimitives.ReadUInt16BigEndian(data);
        var body = data[2..];
        switch (opcode)
        {
            case OpRead or OpWrite:
                if (!NextString(ref body, out var name) || !NextString(ref body, out var mode)) return false;
                packet = new TftpRequest(opcode == OpWrite, name, ParseMode(mode), ParseOptions(body));
                return true;
            case OpData when body.Length >= 2:
                packet = new TftpData(BinaryPrimitives.ReadUInt16BigEndian(body), body[2..].ToArray());
                return true;
            case OpAck when body.Length >= 2:
                packet = new TftpAck(BinaryPrimitives.ReadUInt16BigEndian(body));
                return true;
            case OpError when body.Length >= 2:
                var text = body[2..];
                var end = text.IndexOf((byte)0);
                packet = new TftpError(BinaryPrimitives.ReadUInt16BigEndian(body),
                    Encoding.UTF8.GetString(end < 0 ? text : text[..end]));
                return true;
            case OpOptionAck:
                packet = new TftpOptionAck(ParseOptions(body));
                return true;
            default:
                return false;
        }
    }

    private static bool NextString(ref ReadOnlySpan<byte> data, out string text)
    {
        var end = data.IndexOf((byte)0);
        text = end < 0 ? "" : Encoding.UTF8.GetString(data[..end]);
        if (end < 0) return false;
        data = data[(end + 1)..];
        return true;
    }

    private static TftpMode ParseMode(string mode)
        => mode.Equals("octet", StringComparison.OrdinalIgnoreCase) ? TftpMode.Octet
            : mode.Equals("netascii", StringComparison.OrdinalIgnoreCase) ? TftpMode.NetAscii
            : TftpMode.Unsupported;

    private static TftpOptions ParseOptions(ReadOnlySpan<byte> data)
    {
        var options = new TftpOptions();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (NextString(ref data, out var name) && NextString(ref data, out var text))
        {
            if (!seen.Add(name) || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) continue;
            // 서버는 요청보다 큰 블록 크기로 답할 수 없으므로 작은 값은 올리지 않고 버린다
            if (name.Equals("blksize", StringComparison.OrdinalIgnoreCase) && value >= TftpOptions.MinBlockSize)
                options = options with { BlockSize = (int)Math.Min(value, TftpOptions.MaxBlockSize) };
            else if (name.Equals("tsize", StringComparison.OrdinalIgnoreCase))
                options = options with { TransferSize = value };
            else if (name.Equals("timeout", StringComparison.OrdinalIgnoreCase) && value is >= 1 and <= 255)
                options = options with { Timeout = (int)value };
        }
        return options;
    }

    private protected static byte[] Build(ushort opcode, ushort number, ReadOnlySpan<byte> rest)
    {
        var data = new byte[4 + rest.Length];
        BinaryPrimitives.WriteUInt16BigEndian(data, opcode);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), number);
        rest.CopyTo(data.AsSpan(4));
        return data;
    }

    private protected static byte[] BuildStrings(ushort opcode, IEnumerable<string> strings)
    {
        var data = new List<byte> { 0, (byte)opcode };
        foreach (var text in strings)
        {
            data.AddRange(Encoding.UTF8.GetBytes(text));
            data.Add(0);
        }
        return data.ToArray();
    }

    private protected static IEnumerable<string> OptionStrings(TftpOptions options)
    {
        if (options.BlockSize is { } block) { yield return "blksize"; yield return block.ToString(CultureInfo.InvariantCulture); }
        if (options.TransferSize is { } size) { yield return "tsize"; yield return size.ToString(CultureInfo.InvariantCulture); }
        if (options.Timeout is { } timeout) { yield return "timeout"; yield return timeout.ToString(CultureInfo.InvariantCulture); }
    }
}

/// <summary>RRQ(IsWrite가 false)와 WRQ.</summary>
public sealed record TftpRequest(bool IsWrite, string FileName, TftpMode Mode, TftpOptions Options) : TftpPacket
{
    public override byte[] ToBytes()
    {
        var mode = Mode switch { TftpMode.Octet => "octet", TftpMode.NetAscii => "netascii", _ => "mail" };
        return BuildStrings(IsWrite ? OpWrite : OpRead, [FileName, mode, .. OptionStrings(Options)]);
    }
}

public sealed record TftpData(ushort Block, ReadOnlyMemory<byte> Payload) : TftpPacket
{
    public override byte[] ToBytes() => Build(OpData, Block, Payload.Span);
}

public sealed record TftpAck(ushort Block) : TftpPacket
{
    public override byte[] ToBytes() => Build(OpAck, Block, []);
}

public sealed record TftpError(ushort Code, string Message) : TftpPacket
{
    public override byte[] ToBytes() => Build(OpError, Code, [.. Encoding.UTF8.GetBytes(Message), 0]);
}

public sealed record TftpOptionAck(TftpOptions Options) : TftpPacket
{
    public override byte[] ToBytes() => BuildStrings(OpOptionAck, OptionStrings(Options));
}
