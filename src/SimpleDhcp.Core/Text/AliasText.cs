namespace SimpleDhcp.Core.Text;

/// <summary>장비 별명 정리 규칙.</summary>
public static class AliasText
{
    public const int MaxLength = 500;

    /// <summary>줄바꿈을 공백으로 바꾼다. 붙여넣기에서 첫 줄만 남지 않게 한다.</summary>
    public static string FlattenLineBreaks(string text)
        => text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>저장 전 정리: 줄바꿈을 공백으로, 앞뒤 공백 제거, 500자 제한.</summary>
    public static string Normalize(string? alias)
    {
        if (string.IsNullOrEmpty(alias)) return "";
        var text = FlattenLineBreaks(alias).Trim();
        return text.Length > MaxLength ? text[..MaxLength] : text;
    }
}
