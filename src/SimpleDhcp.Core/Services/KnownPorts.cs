using System.Collections.ObjectModel;
using System.Globalization;

namespace SimpleDhcp.Core.Services;

public static class KnownPorts
{
    public static IReadOnlyList<int> Default { get; } = new ReadOnlyCollection<int>(
        [21, 22, 23, 80, 81, 102, 443, 502, 554, 1883, 2222, 2323, 4840, 5000, 5900, 8000, 8080, 8081, 8443, 8883, 8888, 9100, 44818]);

    public static ServiceKind Guess(int port) => port switch
    {
        21 => ServiceKind.Ftp,
        22 or 2222 => ServiceKind.Ssh,
        23 or 2323 => ServiceKind.Telnet,
        80 or 81 or 5000 or 8000 or 8080 or 8081 or 8888 => ServiceKind.Http,
        443 or 8443 => ServiceKind.Https,
        102 => ServiceKind.S7,
        502 => ServiceKind.Modbus,
        554 => ServiceKind.Rtsp,
        1883 or 8883 => ServiceKind.Mqtt,
        4840 => ServiceKind.OpcUa,
        5900 => ServiceKind.Vnc,
        9100 => ServiceKind.Printer,
        44818 => ServiceKind.EtherNetIp,
        _ => ServiceKind.Unknown,
    };

    /// <summary>산업용 장비나 프린터가 쓰는 포트. 받은 자료를 명령이나 인쇄물로 처리할 수 있어 아무것도 보내지 않는다.</summary>
    public static bool IsPassiveOnly(int port) => port is 102 or 502 or 4840 or 9100 or 44818
        // 전체 확인에서만 만나는 포트: LPD, IEC 104, MELSEC, FINS, 프린터 보조, DNP3
        or 515 or 2404 or 5007 or 9600 or (>= 9101 and <= 9103) or 20000;

    /// <summary>"22,80,8000-8010" 형식을 읽는다. 결과는 중복 없이 포트 순이며, 실패하면 빈 목록이다.</summary>
    public static bool TryParseList(string text, out IReadOnlyList<int> ports)
    {
        ports = [];
        var set = new SortedSet<int>();
        foreach (var item in (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = item.Split('-', StringSplitOptions.TrimEntries);
            if (ends.Length > 2 || !TryPort(ends[0], out var first) || !TryPort(ends[^1], out var last) || last < first)
                return false;
            for (var port = first; port <= last; port++) set.Add(port);
        }
        if (set.Count == 0) return false;
        ports = set.ToList();
        return true;
    }

    private static bool TryPort(string text, out int port)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
}
