using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace SimpleDhcp.Core.Dhcp;

/// <summary>DHCP 메시지(RFC 2131/2132). 이더넷 하드웨어 주소만 다룬다.</summary>
public sealed class DhcpMessage
{
    private const int SnameOffset = 44, FileOffset = 108, CookieOffset = 236, OptionsOffset = 240, MinLength = 300;
    private const byte Pad = 0, Overload = 52, MessageType = 53, End = 255;
    private const uint MagicCookie = 0x63825363;

    public byte Op { get; set; }
    public uint Xid { get; set; }
    public ushort Secs { get; set; }
    public ushort Flags { get; set; }
    public IPAddress CiAddr { get; set; } = IPAddress.Any;
    public IPAddress YiAddr { get; set; } = IPAddress.Any;
    public IPAddress SiAddr { get; set; } = IPAddress.Any;
    public IPAddress GiAddr { get; set; } = IPAddress.Any;
    public MacAddress ClientMac { get; set; }

    /// <summary>file 필드(부팅 파일 이름). 비었거나 옵션 52로 옵션을 담았으면 null. 보낼 때는 127바이트까지만 쓴다.</summary>
    public string? BootFile { get; set; }

    /// <summary>옵션 코드별 값. 53은 <see cref="Type"/>이 맡는다.</summary>
    public IDictionary<byte, byte[]> Options { get; } = new Dictionary<byte, byte[]>();

    /// <summary>옵션 53. 없거나 알 수 없는 값이면 null.</summary>
    public DhcpMessageType? Type
    {
        get => Options.TryGetValue(MessageType, out var v) && v is [>= 1 and <= 8] ? (DhcpMessageType)v[0] : null;
        set
        {
            if (value is { } type) Options[MessageType] = [(byte)type];
            else Options.Remove(MessageType);
        }
    }

    public static bool TryParse(ReadOnlySpan<byte> data, out DhcpMessage? message)
    {
        message = null;
        if (data.Length < OptionsOffset || data[1] != 1 || data[2] != 6) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(data[CookieOffset..]) != MagicCookie) return false;

        var options = new Dictionary<byte, List<byte>>();
        if (!ReadOptions(data[OptionsOffset..], options)) return false;
        // 52는 본문 옵션 영역의 것만 따른다. file/sname 안의 52는 중첩이라 버린다
        var overload = options.TryGetValue(Overload, out var o) && o is [>= 1 and <= 3] ? o[0] : 0;
        if ((overload & 1) != 0 && !ReadOptions(data[FileOffset..CookieOffset], options)) return false;
        if ((overload & 2) != 0 && !ReadOptions(data[SnameOffset..FileOffset], options)) return false;
        options.Remove(Overload);

        var result = new DhcpMessage
        {
            Op = data[0],
            Xid = BinaryPrimitives.ReadUInt32BigEndian(data[4..]),
            Secs = BinaryPrimitives.ReadUInt16BigEndian(data[8..]),
            Flags = BinaryPrimitives.ReadUInt16BigEndian(data[10..]),
            CiAddr = new IPAddress(data.Slice(12, 4)),
            YiAddr = new IPAddress(data.Slice(16, 4)),
            SiAddr = new IPAddress(data.Slice(20, 4)),
            GiAddr = new IPAddress(data.Slice(24, 4)),
            ClientMac = MacAddress.FromBytes(data.Slice(28, 6)),
            BootFile = (overload & 1) != 0 ? null : ReadText(data[FileOffset..CookieOffset]),
        };
        foreach (var (code, value) in options) result.Options[code] = value.ToArray();
        message = result;
        return true;
    }

    private static string? ReadText(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        if (end >= 0) field = field[..end];
        return field.IsEmpty ? null : Encoding.Latin1.GetString(field);
    }

    /// <summary>옵션 영역 하나를 읽는다. 길이가 영역을 넘으면 false. 같은 코드는 이어 붙인다(RFC 3396).</summary>
    private static bool ReadOptions(ReadOnlySpan<byte> area, Dictionary<byte, List<byte>> options)
    {
        var i = 0;
        while (i < area.Length)
        {
            var code = area[i++];
            if (code == Pad) continue;
            if (code == End) break;
            if (i >= area.Length) return false;
            int length = area[i++];
            if (length > area.Length - i) return false;
            // 뒤 영역에서 읽은 52가 본문의 52에 붙지 않게 한다
            if (code != Overload || !options.ContainsKey(Overload))
            {
                if (!options.TryGetValue(code, out var value)) options[code] = value = [];
                value.AddRange(area.Slice(i, length));
            }
            i += length;
        }
        return true;
    }

    public byte[] ToBytes()
    {
        var body = new List<byte>();
        // 종류(53)를 맨 앞에 둔다
        foreach (var (code, value) in Options.OrderBy(o => o.Key == MessageType ? -1 : o.Key))
        {
            if (code is Pad or End or Overload) continue;
            var offset = 0;
            do
            {
                var length = Math.Min(value.Length - offset, 255);
                body.Add(code);
                body.Add((byte)length);
                body.AddRange(value.AsSpan(offset, length));
                offset += length;
            } while (offset < value.Length);
        }
        body.Add(End);

        var data = new byte[Math.Max(MinLength, OptionsOffset + body.Count)];
        var span = data.AsSpan();
        data[0] = Op;
        data[1] = 1;
        data[2] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], Xid);
        BinaryPrimitives.WriteUInt16BigEndian(span[8..], Secs);
        BinaryPrimitives.WriteUInt16BigEndian(span[10..], Flags);
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], Ipv4.ToUInt(CiAddr));
        BinaryPrimitives.WriteUInt32BigEndian(span[16..], Ipv4.ToUInt(YiAddr));
        BinaryPrimitives.WriteUInt32BigEndian(span[20..], Ipv4.ToUInt(SiAddr));
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], Ipv4.ToUInt(GiAddr));
        for (var i = 0; i < 6; i++) data[28 + i] = (byte)(ClientMac.Value >> (40 - 8 * i));
        if (BootFile is { } file)
        {
            var bytes = Encoding.Latin1.GetBytes(file);
            bytes.AsSpan(0, Math.Min(bytes.Length, CookieOffset - FileOffset - 1)).CopyTo(span[FileOffset..]);
        }
        BinaryPrimitives.WriteUInt32BigEndian(span[CookieOffset..], MagicCookie);
        body.CopyTo(data, OptionsOffset);
        return data;
    }
}
