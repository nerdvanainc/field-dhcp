using System.IO.Compression;
using System.Text;
using SimpleDhcp.Core.Vendors;

namespace SimpleDhcp.Core.Tests.Vendors;

public class VendorDatabaseTests
{
    // 접두사는 IEEE 등록부의 것, 이름은 시험용으로 지어 쓴다
    internal const string Header = "Registry,Assignment,Organization Name,Organization Address\r\n";
    internal const string Mal = Header + "MA-L,286FB9,\"Alpha, \"\"Quoted\"\" Ltd.\",\"Line one\nLine two\"\r\nMA-L,38E2CA,Beta Corp,x\r\n";
    internal const string Mam = Header + "MA-M,C85CE27,Gamma,x\r\nMA-M,741AE09,Private,\r\n";
    internal const string Mas = Header + "MA-S,8C1F64AFA,Delta Inc,x\r\n";

    private static VendorDatabase Parse(string mal = Mal, string mam = Mam, string mas = Mas, DateOnly? date = null)
        => VendorDatabase.FromIeeeCsv(new StringReader(mal), new StringReader(mam), new StringReader(mas), date ?? new DateOnly(2026, 1, 2));

    private static MacAddress M(string s) => MacAddress.TryParse(s, out var m) ? m : throw new ArgumentException(s);

    [Fact]
    public void Parses_quotes_commas_and_newlines()
    {
        var db = Parse();
        Assert.Equal(5, db.Count);
        Assert.Equal(2, db.CountOf(24));
        Assert.Equal(2, db.CountOf(28));
        Assert.Equal(1, db.CountOf(36));
        Assert.Equal(0, db.CountOf(32));
        Assert.Equal("Alpha, \"Quoted\" Ltd.", db.Find(M("28:6F:B9:00:00:01")));
        Assert.Equal("Gamma", db.Find(M("C8:5C:E2:7F:FF:FF")));
        Assert.Null(db.Find(M("C8:5C:E2:80:00:00")));
        Assert.Equal("Delta Inc", db.Find(M("8C:1F:64:AF:A1:23")));
        Assert.Null(db.Find(M("00:00:00:11:22:33")));
    }

    [Fact]
    public void Longest_prefix_wins()
    {
        var db = Parse(mal: Header + "MA-L,8C1F64,Parent,x\r\n");
        Assert.Equal("Delta Inc", db.Find(M("8C:1F:64:AF:A0:00")));
        Assert.Equal("Parent", db.Find(M("8C:1F:64:00:00:00")));
    }

    [Fact]
    public void Locally_administered_mac_has_no_vendor()
        => Assert.Null(Parse(mal: Header + "MA-L,2A6FB9,X,x\r\n").Find(M("2A:6F:B9:00:00:01")));

    [Fact]
    public void Skips_bad_rows_and_rejects_bad_header()
    {
        var db = Parse(mal: Header + "MA-L,ZZZZZZ,Bad,x\r\nMA-L,12345,Short,x\r\nMA-M,286FB9,WrongRegistry,x\r\nMA-L,38E2CA,,x\r\nMA-L,286FB9,Ok,x\r\n\r\n");
        Assert.Equal(1, db.CountOf(24));
        Assert.Throws<InvalidDataException>(() => Parse(mal: "<html>denied</html>"));
        Assert.Throws<InvalidDataException>(() => Parse(mas: ""));
    }

    [Fact]
    public void Save_and_Load_round_trip()
    {
        var ms = new MemoryStream();
        Parse().Save(ms);
        ms.Position = 0;
        var back = VendorDatabase.Load(ms);
        Assert.Equal(new DateOnly(2026, 1, 2), back.Date);
        Assert.Equal(5, back.Count);
        Assert.Equal("Delta Inc", back.Find(M("8C:1F:64:AF:A1:23")));
    }

    [Fact]
    public void Load_rejects_damaged_data()
    {
        Assert.ThrowsAny<InvalidDataException>(() => VendorDatabase.Load(new MemoryStream(Encoding.UTF8.GetBytes("plain text"))));
        Assert.Throws<InvalidDataException>(() => VendorDatabase.Load(Gz("nothing\n")));
        // 항목 수가 머리글과 다르면(잘린 파일) 거부한다
        Assert.Throws<InvalidDataException>(() => VendorDatabase.Load(Gz("#vendors 2026-01-02 2\n286FB9\tA\n")));
        Assert.Throws<InvalidDataException>(() => VendorDatabase.Load(Gz("#vendors 2026-01-02 1\nXYZ\tA\n")));
    }

    private static MemoryStream Gz(string text)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(text));
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void Embedded_database_is_complete()
    {
        var db = VendorDatabase.LoadEmbedded();
        Assert.Equal(new DateOnly(2026, 12, 25), db.Date);
        Assert.True(db.CountOf(24) > 30000);
        Assert.True(db.CountOf(28) > 5000);
        Assert.True(db.CountOf(36) > 5000);
        Assert.Contains("Espressif", db.Find(M("24:0A:C4:00:00:01")));
    }
}
