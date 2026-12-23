using System.Text.RegularExpressions;
using JobRadar.Api.Styles;

namespace JobRadar.Api.Tests.Styles;

/// <summary>
/// /sources (#352): the Board setup button lives in .form-actions and only the Website radio decides whether it or
/// 'Add source' is the visible primary button. The served sources.css is read as text, one selector at a time.
/// </summary>
public sealed partial class SourcesStylesheetTests
{
    private const string BoardChecked = "input[name=\"Website\"][value=\"Board\"]:checked";
    private const string NonBoardChecked = "input[name=\"Website\"]:not([value=\"Board\"]):checked";

    [Fact]
    public void NoRuleHidesTheBoardSetupButtonWhileTheBoardWebsiteIsChecked()
    {
        var hiding = HidingSelectors();

        Assert.DoesNotContain(hiding, s => s.Contains(".btn-setup", StringComparison.Ordinal) && !s.Contains(NonBoardChecked, StringComparison.Ordinal));
        Assert.DoesNotContain(hiding, s => s.Contains(".setup-hint", StringComparison.Ordinal) && !s.Contains(NonBoardChecked, StringComparison.Ordinal));
    }

    [Fact]
    public void TheBoardAddButtonRuleAndTheNewFilterRuleDoNotMatchTheSetupButton()
    {
        var hiding = HidingSelectors();

        var addButton = Assert.Single(hiding, s => s.EndsWith(" .btn-add", StringComparison.Ordinal));
        Assert.Contains(BoardChecked, addButton, StringComparison.Ordinal);
        Assert.Contains(hiding, s => s.Contains(BoardChecked, StringComparison.Ordinal) && s.EndsWith(" .count-site", StringComparison.Ordinal));
        Assert.Contains(".source-form:has(#choice-new:not(:checked)) .new-filter", hiding);
        Assert.Contains(".source-form:has(" + BoardChecked + ") .new-filter .check-row", hiding);
    }

    [Fact]
    public void WhileAnotherWebsiteIsCheckedTheSetupButtonAndItsHintAreHidden()
    {
        var hiding = HidingSelectors();

        Assert.Contains(".source-form:has(" + NonBoardChecked + ") .btn-setup", hiding);
        Assert.Contains(".source-form:has(" + NonBoardChecked + ") .setup-hint", hiding);
    }

    private static List<string> HidingSelectors()
    {
        var css = Comments().Replace(SourcesCss(), string.Empty);
        return [.. Rules().Matches(css)
            .Where(rule => DisplayNone().IsMatch(rule.Groups["body"].Value))
            .SelectMany(rule => rule.Groups["selectors"].Value.Split(','))
            .Select(selector => Whitespace().Replace(selector, " ").Trim())];
    }

    private static string SourcesCss()
    {
        using var stream = typeof(Stylesheets).Assembly.GetManifestResourceStream("JobRadar.Api.Styles.sources.css")
            ?? throw new InvalidOperationException("sources.css is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex("/\\*.*?\\*/", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex("(?<selectors>[^{}]+)\\{(?<body>[^{}]*)\\}")]
    private static partial Regex Rules();

    [GeneratedRegex("display\\s*:\\s*none")]
    private static partial Regex DisplayNone();

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();
}
