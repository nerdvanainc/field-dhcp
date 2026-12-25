using System.Globalization;

namespace SimpleDhcp.Core.Text;

/// <summary>화면 문구 표. 언어는 "ko" 또는 "en"이다.</summary>
public static partial class Strings
{
    private static readonly Dictionary<string, (string Ko, string En)> Table = new()
    {
        // 키는 "service." + ServiceKind 이름의 소문자다
        ["service.unknown"] = ("알 수 없음", "Unknown"),
        ["service.ftp"] = ("FTP", "FTP"),
        ["service.ssh"] = ("SSH", "SSH"),
        ["service.telnet"] = ("TELNET", "Telnet"),
        ["service.http"] = ("HTTP", "HTTP"),
        ["service.https"] = ("HTTPS", "HTTPS"),
        ["service.modbus"] = ("Modbus", "Modbus"),
        ["service.s7"] = ("S7", "S7"),
        ["service.rtsp"] = ("RTSP", "RTSP"),
        ["service.mqtt"] = ("MQTT", "MQTT"),
        ["service.opcua"] = ("OPC UA", "OPC UA"),
        ["service.vnc"] = ("VNC", "VNC"),
        ["service.printer"] = ("프린터", "Printer"),
        ["service.ethernetip"] = ("EtherNet/IP", "EtherNet/IP"),
    };

    /// <summary>화면 언어를 정한다. "ko"/"en" 명시값이 우선이고, 그 외("auto" 포함)는 UI 문화권을 따른다.</summary>
    public static string ResolveLanguage(string? setting, CultureInfo ui)
    {
        if (setting is "ko" or "en") return setting;
        return ui.TwoLetterISOLanguageName == "ko" ? "ko" : "en";
    }

    static Strings()
    {
        // 화면 문구는 Strings.Ui.cs, 오류와 알림 코드는 Strings.Codes.cs에 둔다
        foreach (var (key, text) in Ui.Concat(Codes).Concat(Static)) Table.Add(key, text);
    }

    public static IReadOnlyCollection<string> Keys => Table.Keys;

    /// <summary>키에 해당하는 문구. "en"이 아니면 한국어를 돌려준다. 없는 키는 예외이다.</summary>
    public static string Get(string key, string language)
    {
        var (ko, en) = Table[key];
        return language == "en" ? en : ko;
    }
}
