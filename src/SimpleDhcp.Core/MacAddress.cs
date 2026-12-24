using System.Globalization;

namespace SimpleDhcp.Core;

/// <summary>48비트 MAC 주소. 문자열 표기는 대문자, 콜론 구분이다.</summary>
public readonly record struct MacAddress(ulong Value)
{
    public static MacAddress FromBytes(ReadOnlySpan<byte> b)
    {
        if (b.Length != 6) throw new ArgumentException("MAC must be 6 bytes", nameof(b));
        ulong v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return new MacAddress(v);
    }

    /// <summary>콜론/하이픈 구분을 읽는다. macOS arp처럼 앞의 0이 빠진 "0:1b:2:..."도 받는다.</summary>
    public static bool TryParse(string? text, out MacAddress mac)
    {
        mac = default;
        var parts = text?.Trim().Split(':', '-');
        if (parts is not { Length: 6 }) return false;
        ulong v = 0;
        foreach (var p in parts)
        {
            if (p.Length is 0 or > 2 || !byte.TryParse(p, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var x))
                return false;
            v = (v << 8) | x;
        }
        mac = new MacAddress(v);
        return true;
    }

    private byte First => (byte)(Value >> 40);
    public bool IsLocallyAdministered => (First & 2) != 0;

    /// <summary>한 장치를 가리킬 수 있는 주소인지(0, 브로드캐스트, 멀티캐스트 제외).</summary>
    public bool IsUnicastDevice => Value != 0 && (First & 1) == 0;

    public override string ToString()
    {
        var v = Value;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => ((byte)(v >> (40 - 8 * i))).ToString("X2", CultureInfo.InvariantCulture)));
    }
}
