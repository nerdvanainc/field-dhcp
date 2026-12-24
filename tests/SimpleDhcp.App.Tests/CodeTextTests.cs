using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.Core.Text;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Tests;

public class CodeTextTests
{
    private static IEnumerable<string> Codes(Type type) => type.GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);

    private static IEnumerable<string> RuleCodes([CallerFilePath] string here = "")
    {
        var source = File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!,
            "../../src/SimpleDhcp.Core/Dhcp/DhcpConfigRules.cs"));
        return Regex.Matches(source, "return \"([a-z\\-]+)\"").Select(m => m.Groups[1].Value).Distinct();
    }

    [Fact]
    public void Every_error_notice_and_rule_code_has_text_in_both_languages()
    {
        var keys = Codes(typeof(ErrorCodes)).Select(c => "error." + c)
            .Concat(Codes(typeof(NoticeCodes)).Select(c => "notice." + c))
            .Concat(RuleCodes().Select(c => "config." + c)).ToList();
        Assert.True(keys.Count > 50);
        var missing = keys.Where(k => !Strings.Keys.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "missing: " + string.Join(", ", missing));
        Assert.All(Strings.Keys, k =>
        {
            Assert.NotEmpty(Strings.Get(k, "ko"));
            Assert.NotEmpty(Strings.Get(k, "en"));
        });
    }

    [Theory]
    [InlineData("ko")]
    [InlineData("en")]
    public void Known_codes_render_even_without_their_arguments(string language)
    {
        foreach (var code in Codes(typeof(ErrorCodes))) Assert.NotEmpty(CodeText.Error(code, [], language).Text);
        foreach (var code in Codes(typeof(NoticeCodes))) Assert.NotEmpty(CodeText.Notice(code, [], language).Text);
    }

    [Fact]
    public void Unknown_codes_are_shown_as_they_are()
    {
        Assert.Contains("brand-new-code", CodeText.Error("brand-new-code", ["{0}", "x"], "en").Text);
        Assert.Contains("other-new", CodeText.Notice("other-new", [], "ko").Text);
        Assert.Contains("strange-rule", CodeText.Error(ErrorCodes.ConfigInvalid, ["strange-rule"], "en").Text);
    }

    [Fact]
    public void Reasons_go_to_the_detail_line()
    {
        var (text, detail) = CodeText.Error(ErrorCodes.AddressFailed, ["IOException: boom"], "en");
        Assert.DoesNotContain("boom", text);
        Assert.Equal("IOException: boom", detail);
    }
}
