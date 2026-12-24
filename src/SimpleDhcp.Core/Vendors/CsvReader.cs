using System.Text;

namespace SimpleDhcp.Core.Vendors;

/// <summary>RFC 4180 CSV. 따옴표 안의 쉼표, 줄바꿈, 두 개짜리 따옴표를 처리한다.</summary>
internal static class CsvReader
{
    private const int MaxFieldLength = 64 * 1024;

    public static IEnumerable<List<string>> Read(TextReader reader)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        int c;
        while ((c = reader.Read()) >= 0)
        {
            any = true;
            if (field.Length > MaxFieldLength) throw new InvalidDataException("CSV field is too long");
            if (quoted)
            {
                if (c != '"') field.Append((char)c);
                else if (reader.Peek() == '"') field.Append((char)reader.Read());
                else quoted = false;
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && reader.Peek() == '\n') reader.Read();
                row.Add(field.ToString());
                field.Clear();
                yield return row;
                row = new List<string>();
                any = false;
            }
            else field.Append((char)c);
        }
        if (quoted) throw new InvalidDataException("CSV ends inside a quoted field");
        if (any)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }
}
