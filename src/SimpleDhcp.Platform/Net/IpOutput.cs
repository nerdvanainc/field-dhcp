using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Platform;

internal sealed record IpAddressLine(string Device, IPAddress Address, int PrefixLength, bool Dynamic, string? Label);

/// <summary>"ip -4 -o addr show"의 해석. 한 줄에 주소 하나다.</summary>
internal static class IpOutput
{
    public static IReadOnlyList<IpAddressLine> Parse(string text)
    {
        var result = new List<IpAddressLine>();
        foreach (var line in text.Split('\n'))
        {
            var end = line.IndexOf('\\');
            var f = (end < 0 ? line : line[..end]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 4 || f[2] != "inet") continue;
            var slash = f[3].IndexOf('/');
            var text4 = slash < 0 ? f[3] : f[3][..slash];
            var prefix = 32;
            if (slash >= 0 && !int.TryParse(f[3].AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefix)) continue;
            if (!IPAddress.TryParse(text4, out var address) || address.AddressFamily != AddressFamily.InterNetwork) continue;
            // 표시(label)는 줄의 마지막 낱말이다. 표시가 없으면 장치 이름이 온다
            var last = f[^1];
            var device = f[1].Split('@')[0];
            result.Add(new(device, address, prefix, f.Contains("dynamic"),
                last.StartsWith(device + ":", StringComparison.Ordinal) ? last : null));
        }
        return result;
    }
}
