using System.Text;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.Core.Services;

/// <summary>장비의 응답으로 서비스를 판별한다. 어떤 입력에도 예외를 내지 않는다.</summary>
public static class BannerClassifier
{
    private const int MaxDetailLength = 80;
    private const byte Iac = 0xFF, Se = 0xF0, Sb = 0xFA, Will = 0xFB, Dont = 0xFE;

    /// <summary>접속만 확인하고 자료를 주고받지 않는 포트.</summary>
    internal static bool IsConnectOnly(int port) => KnownPorts.IsPassiveOnly(port) || port is 443 or 8443;

    /// <param name="banner">장비가 먼저 보낸 자료.</param>
    /// <param name="httpReply">HEAD 요청을 보내고 받은 자료.</param>
    public static ServiceInfo Classify(int port, ReadOnlySpan<byte> banner, ReadOnlySpan<byte> httpReply)
    {
        if (IsConnectOnly(port)) return new ServiceInfo(port, KnownPorts.Guess(port), false, null);

        var data = banner.IsEmpty ? httpReply : banner;

        if (data.StartsWith("SSH-"u8)) return Confirmed(port, ServiceKind.Ssh, FirstLine(data));
        if (data.StartsWith("RFB "u8)) return Confirmed(port, ServiceKind.Vnc, FirstLine(data));
        if (data.StartsWith("HTTP/"u8)) return Confirmed(port, ServiceKind.Http, ServerHeader(data) ?? FirstLine(data));
        if (data.StartsWith("RTSP/"u8)) return Confirmed(port, ServiceKind.Rtsp, ServerHeader(data) ?? FirstLine(data));
        if (data.Length >= 2 && data[0] == Iac && data[1] >= Sb && data[1] < Iac)
            return Confirmed(port, ServiceKind.Telnet, Clean(StripNegotiation(data)));
        if (data.StartsWith("220 "u8) || data.StartsWith("220-"u8))
        {
            var line = FirstLine(data);
            // SMTP도 220으로 인사한다
            if (line is not null && !line.Contains("SMTP", StringComparison.OrdinalIgnoreCase))
                return Confirmed(port, ServiceKind.Ftp, line);
        }
        if (port is 23 or 2323 && Clean(data) is { } text) return Confirmed(port, ServiceKind.Telnet, text);

        return new ServiceInfo(port, KnownPorts.Guess(port), false, FirstLine(data));
    }

    private static ServiceInfo Confirmed(int port, ServiceKind kind, string? detail) => new(port, kind, true, detail);

    private static string? Clean(ReadOnlySpan<byte> data)
    {
        var text = DeviceText.Clean(Encoding.UTF8.GetString(data), MaxDetailLength);
        return text.Length > 0 ? text : null;
    }

    private static string? FirstLine(ReadOnlySpan<byte> data)
    {
        data = data.TrimStart("\r\n"u8);
        var end = data.IndexOfAny((byte)'\r', (byte)'\n');
        return Clean(end < 0 ? data : data[..end]);
    }

    private static string? ServerHeader(ReadOnlySpan<byte> reply)
    {
        foreach (var line in Encoding.UTF8.GetString(reply).Split('\n'))
        {
            if (line.Trim().Length == 0) break;
            if (!line.StartsWith("Server:", StringComparison.OrdinalIgnoreCase)) continue;
            var value = DeviceText.Clean(line["Server:".Length..], MaxDetailLength);
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    // IAC 명령을 빼고 글자만 남긴다. 잘린 명령은 버린다
    private static byte[] StripNegotiation(ReadOnlySpan<byte> data)
    {
        var text = new List<byte>(data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != Iac) { text.Add(data[i]); continue; }
            if (++i >= data.Length) break;
            if (data[i] is >= Will and <= Dont) i++;
            else if (data[i] == Sb)
            {
                while (i + 1 < data.Length && !(data[i] == Iac && data[i + 1] == Se)) i++;
                i++;
            }
        }
        return text.ToArray();
    }
}
