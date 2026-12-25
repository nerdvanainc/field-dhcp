using System.Net;
using System.Text;
using SimpleDhcp.Core.Export;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Tests.Export;

public sealed class DeviceCsvTests
{
    private static readonly TimeZoneInfo Kst = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(9), "t", "t");
    private static readonly DateTimeOffset First = new(2026, 3, 2, 0, 0, 0, TimeSpan.Zero);

    private static DeviceRow Row(string alias = "bench", string host = "alpha", string vendor = "Vendor",
        DeviceKind kind = DeviceKind.Dhcp, params ServiceInfo[] services)
        => new(alias, "192.0.2.100", "02:00:00:00:00:01", vendor, host, kind, First, First.AddSeconds(90), services);

    private static string Line(DeviceRow row, string language = "en")
        => DeviceCsv.Build([row], language, Kst).Split("\r\n")[1];

    [Fact]
    public void 머리글과_한_줄()
    {
        var text = DeviceCsv.Build([Row(services: [new(22, ServiceKind.Ssh, true, "SSH-2.0"), new(502, ServiceKind.Modbus, false, null),
            new(1234, ServiceKind.Unknown, true, null)])], "en", Kst);
        Assert.Equal("Alias,IP,MAC,Vendor,Host name,Type,Adapter,First seen,Last seen,Services\r\n"
            + "bench,192.0.2.100,02:00:00:00:00:01,Vendor,alpha,DHCP,,2026-03-02 09:00:00,2026-03-02 09:01:30,22 SSH; 502 Modbus ?; 1234\r\n", text);
        Assert.StartsWith("별명,IP,MAC,제조사,호스트 이름,종류,어댑터,처음 본 시각,마지막 시각,서비스\r\n", DeviceCsv.Build([], "ko", Kst));
    }

    [Fact]
    public void 고정_IP_장비는_종류가_다르고_모르는_시각은_비운다()
    {
        Assert.Contains(",고정 IP,", Line(Row(kind: DeviceKind.Static), "ko"));
        Assert.Contains(",DHCP,,,2026-03-02", Line(Row() with { FirstSeen = null }));
    }

    [Fact]
    public void 어댑터_열은_종류_다음이고_수식도_막는다()
        => Assert.Contains(",DHCP,'=Ethernet 2,2026-03-02", Line(Row() with { Adapter = "=Ethernet 2" }));

    [Theory]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("cr\rhere", "\"cr\rhere\"")]
    [InlineData(" padded ", "\" padded \"")]
    [InlineData("한글 장비", "한글 장비")]
    public void 쉼표와_따옴표와_줄바꿈을_감싼다(string value, string cell)
        => Assert.StartsWith(cell + ",192.0.2.100,", DeviceCsv.Build([Row(alias: value)], "en", Kst).Split("Services\r\n")[1]);

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+82")]
    [InlineData("-cmd")]
    [InlineData("@SUM(A1)")]
    [InlineData("\tx")]
    [InlineData("\rx")]
    [InlineData("＝1+1")]
    [InlineData("＋82")]
    [InlineData("－cmd")]
    [InlineData("＠SUM(A1)")]
    public void 수식으로_시작하는_문자열은_별명까지_작은따옴표를_붙인다(string value)
    {
        var body = DeviceCsv.Build([Row(alias: value, host: value, vendor: value)], "en", Kst).Split("Services\r\n")[1];
        var cell = value[0] == '\r' ? $"\"'{value}\"" : "'" + value;
        Assert.StartsWith($"{cell},192.0.2.100,02:00:00:00:00:01,{cell},{cell},DHCP", body);
    }

    [Fact]
    public void 수식_방지와_따옴표_감싸기를_함께_한다()
        => Assert.StartsWith("\"'=HYPERLINK(\"\"x\"\",\"\"y\"\")\",", Line(Row(alias: "=HYPERLINK(\"x\",\"y\")")));

    [Fact]
    public void BOM이_있는_UTF8이다()
    {
        var bytes = DeviceCsv.Encode("별명\r\n");
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes.Take(3));
        Assert.Equal("별명\r\n", Encoding.UTF8.GetString(bytes[3..]));
    }
}
