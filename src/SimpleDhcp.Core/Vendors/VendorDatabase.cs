using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace SimpleDhcp.Core.Vendors;

/// <summary>
/// MAC 접두사에서 제조사 이름을 찾는다. 만든 뒤에는 바뀌지 않으므로 여러 스레드에서 읽어도 된다.
/// 파일 형식은 gzip 텍스트이다. 머리글 "#vendors 날짜 항목수" 뒤에 "접두사16진\t이름" 줄이 온다.
/// </summary>
public sealed class VendorDatabase
{
    private const string Magic = "#vendors";
    private const string DateFormat = "yyyy-MM-dd";
    private const string ResourceName = "vendors.txt.gz";
    private const int MaxEntries = 500_000;
    private const int MaxNameLength = 200;

    // 긴 접두사부터 찾는다
    private static readonly int[] Lengths = [36, 28, 24];

    private readonly Dictionary<int, Dictionary<ulong, string>> tables;

    private VendorDatabase(DateOnly date, Dictionary<int, Dictionary<ulong, string>> tables)
    {
        Date = date;
        this.tables = tables;
    }

    public DateOnly Date { get; }
    public int Count => tables.Values.Sum(t => t.Count);
    public int CountOf(int prefixBits) => tables.TryGetValue(prefixBits, out var t) ? t.Count : 0;

    public string? Find(MacAddress mac)
    {
        // 임의로 만든 MAC은 접두사가 우연히 겹쳐도 제조사와 무관하다
        if (mac.IsLocallyAdministered) return null;
        foreach (var bits in Lengths)
            if (tables[bits].TryGetValue(mac.Value >> (48 - bits), out var name))
                return name;
        return null;
    }

    public static VendorDatabase LoadEmbedded()
    {
        using var stream = typeof(VendorDatabase).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException("Embedded vendor list is missing");
        return Load(stream);
    }

    public static VendorDatabase Load(Stream gz)
    {
        using var zip = new GZipStream(gz, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        var header = reader.ReadLine()?.Split(' ');
        if (header is not { Length: 3 } || header[0] != Magic
            || !DateOnly.TryParseExact(header[1], DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || !int.TryParse(header[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count > MaxEntries)
            throw new InvalidDataException("Not a vendor list");

        var tables = EmptyTables();
        var read = 0;
        while (reader.ReadLine() is { } line)
        {
            var tab = line.IndexOf('\t');
            if (++read > count || tab < 0 || !TryPrefix(line.AsSpan(0, tab), out var bits, out var prefix))
                throw new InvalidDataException("Damaged vendor list");
            tables[bits][prefix] = line[(tab + 1)..];
        }
        // 잘린 gzip은 예외 없이 끝날 수 있어서 항목 수로 확인한다
        if (read != count) throw new InvalidDataException("Truncated vendor list");
        return new VendorDatabase(date, tables);
    }

    public void Save(Stream gz)
    {
        using var zip = new GZipStream(gz, CompressionLevel.SmallestSize, leaveOpen: true);
        using var writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\n" };
        writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Magic} {Date.ToString(DateFormat, CultureInfo.InvariantCulture)} {Count}"));
        foreach (var bits in Lengths.Reverse())
            foreach (var (prefix, name) in tables[bits].OrderBy(p => p.Key))
                writer.WriteLine(prefix.ToString("X" + bits / 4, CultureInfo.InvariantCulture) + "\t" + name);
    }

    public static VendorDatabase FromIeeeCsv(TextReader mal, TextReader mam, TextReader mas, DateOnly date)
    {
        var tables = EmptyTables();
        AddRegistry(mal, "MA-L", 24, tables[24]);
        AddRegistry(mam, "MA-M", 28, tables[28]);
        AddRegistry(mas, "MA-S", 36, tables[36]);
        return new VendorDatabase(date, tables);
    }

    private static void AddRegistry(TextReader csv, string registry, int bits, Dictionary<ulong, string> table)
    {
        var header = true;
        foreach (var row in CsvReader.Read(csv))
        {
            if (header)
            {
                if (row is not ["Registry" or "\uFEFFRegistry", "Assignment", "Organization Name", ..])
                    throw new InvalidDataException($"Unexpected {registry} CSV header");
                header = false;
                continue;
            }
            if (row.Count < 3 || row[0] != registry) continue;
            if (!TryPrefix(row[1].Trim(), out var found, out var prefix) || found != bits) continue;
            var name = Clean(row[2]);
            if (name.Length > 0) table[prefix] = name;
        }
        if (header) throw new InvalidDataException($"Empty {registry} CSV");
    }

    private static Dictionary<int, Dictionary<ulong, string>> EmptyTables()
        => Lengths.ToDictionary(b => b, _ => new Dictionary<ulong, string>());

    private static bool TryPrefix(ReadOnlySpan<char> hex, out int bits, out ulong prefix)
    {
        bits = hex.Length * 4;
        prefix = 0;
        return bits is 24 or 28 or 36
               && ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out prefix);
    }

    // 외부에서 받은 글자를 화면과 파일에 그대로 넣지 않는다
    private static string Clean(string name)
    {
        var chars = name.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var text = new string(chars).Trim();
        return text.Length > MaxNameLength ? text[..MaxNameLength] : text;
    }
}
