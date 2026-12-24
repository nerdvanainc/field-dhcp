using System.Globalization;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.Core.Tests.Text;

public class TextTests
{
    [Fact]
    public void 별명을_정리한다()
    {
        Assert.Equal("", AliasText.Normalize(null));
        Assert.Equal("a b c d", AliasText.Normalize("  a\r\nb\rc\nd  "));
        Assert.Equal(AliasText.MaxLength, AliasText.Normalize(new string('a', 600)).Length);
    }

    [Theory]
    [InlineData(null, 10, "")]
    [InlineData("  a\u0000\u001b\u007f\u0085b  ", 10, "ab")]
    [InlineData("a\t\r\nb", 10, "a b")]
    [InlineData("한글 이름", 10, "한글 이름")]
    [InlineData("a\u202Eb\uFEFFc\uFFFDd\uE000e", 10, "abcde")]
    [InlineData("abcdef", 3, "abc")]
    public void 장비가_보낸_글자를_정리한다(string? text, int max, string expected)
        => Assert.Equal(expected, DeviceText.Clean(text, max));

    [Fact]
    public void 잘라도_대리쌍을_나누지_않는다()
    {
        Assert.Equal("a", DeviceText.Clean("a\U0001F600", 2));
        Assert.Equal("ab", DeviceText.Clean("a\uD800b", 5));
    }

    [Theory]
    [InlineData("ko", "en-US", "ko")]
    [InlineData("en", "ko-KR", "en")]
    [InlineData("auto", "ko-KR", "ko")]
    [InlineData("auto", "fr-FR", "en")]
    [InlineData(null, "ko-KR", "ko")]
    public void 언어를_고른다(string? setting, string culture, string expected)
        => Assert.Equal(expected, Strings.ResolveLanguage(setting, CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void 모든_서비스_이름이_두_언어로_있다()
    {
        foreach (var kind in Enum.GetValues<ServiceKind>())
        {
            var key = "service." + kind.ToString().ToLowerInvariant();
            Assert.Contains(key, Strings.Keys);
            Assert.NotEmpty(Strings.Get(key, "ko"));
            Assert.NotEmpty(Strings.Get(key, "en"));
        }
        Assert.Equal("프린터", Strings.Get("service.printer", "ko"));
        Assert.Equal("Printer", Strings.Get("service.printer", "en"));
        Assert.Throws<KeyNotFoundException>(() => Strings.Get("nope", "en"));
    }
}
