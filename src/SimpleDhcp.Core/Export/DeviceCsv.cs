using System.Globalization;
using System.Text;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.Core.Export;

public enum DeviceKind { Dhcp, Static }

/// <param name="FirstSeen">모르면 null.</param>
public sealed record DeviceRow(
    string Alias, string Address, string Mac, string Vendor, string HostName, DeviceKind Kind,
    DateTimeOffset? FirstSeen, DateTimeOffset LastSeen, IReadOnlyList<ServiceInfo> Services, string Adapter = "");

/// <summary>장비 목록 CSV(설계 12장).</summary>
public static class DeviceCsv
{
    private static readonly string[] Columns = ["alias", "ip", "mac", "vendor", "host", "type", "adapter", "first", "last", "services"];

    public static string Build(IEnumerable<DeviceRow> rows, string language, TimeZoneInfo zone)
    {
        string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        var text = new StringBuilder();
        void Line(IEnumerable<string> cells) => text.AppendJoin(',', cells.Select(Cell)).Append("\r\n");

        Line(Columns.Select(c => Strings.Get("ui.csv_" + c, language)));
        foreach (var row in rows)
            Line(
            [
                row.Alias, row.Address, row.Mac, row.Vendor, row.HostName,
                row.Kind switch
                {
                    DeviceKind.Dhcp => "DHCP",
                    DeviceKind.Static => Strings.Get("ui.csv_static", language),
                    _ => throw new ArgumentOutOfRangeException(nameof(rows), row.Kind, "Unknown device kind"),
                },
                row.Adapter,
                row.FirstSeen is { } first ? Time(first) : "",
                Time(row.LastSeen),
                string.Join("; ", row.Services.Select(s => Service(s, language))),
            ]);
        return text.ToString();
    }

    /// <summary>Excel이 한글을 읽도록 BOM을 붙인다.</summary>
    public static byte[] Encode(string csv) => [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(csv)];

    private static string Service(ServiceInfo s, string language)
    {
        var text = s.Port.ToString(CultureInfo.InvariantCulture);
        if (s.Kind != ServiceKind.Unknown) text += " " + Strings.Get("service." + s.Kind.ToString().ToLowerInvariant(), language);
        return s.Confirmed ? text : text + " ?";
    }

    private static string Cell(string value)
    {
        // 장비가 보낸 문자열과 별명이 Excel에서 수식으로 실행되지 않게 한다
        // 전각 문자도 수식으로 읽는 표 프로그램이 있다
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠' or '\t' or '\r') value = "'" + value;
        return value.AsSpan().ContainsAny(",\"\r\n") || value.StartsWith(' ') || value.EndsWith(' ')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}
