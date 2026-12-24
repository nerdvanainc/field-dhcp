using System.Globalization;
using System.Text;

namespace SimpleDhcp.Core.Text;

/// <summary>장비가 보낸 문자열은 신뢰하지 않는다. 화면과 파일에 넣기 전에 여기를 거친다.</summary>
public static class DeviceText
{
    /// <summary>탭과 줄바꿈은 공백 하나로 바꾸고, 그 밖의 보이지 않는 글자는 지운 뒤 maxLength자로 자른다.</summary>
    public static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var result = new StringBuilder();
        var space = false;
        // 짝 없는 대리 문자는 EnumerateRunes가 U+FFFD로 바꾸므로 아래에서 함께 지워진다
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is ' ' or '\t' or '\r' or '\n')
            {
                space = result.Length > 0;
                continue;
            }
            // 방향 뒤집기(Format) 같은 글자는 다른 내용처럼 보이게 만들 수 있다
            if (rune.Value == 0xFFFD || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (result.Length + rune.Utf16SequenceLength + (space ? 1 : 0) > maxLength) break;
            if (space) result.Append(' ');
            space = false;
            result.Append(rune.ToString());
        }
        return result.ToString();
    }
}
