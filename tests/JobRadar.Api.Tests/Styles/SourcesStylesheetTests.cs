using System.Text.RegularExpressions;
using JobRadar.Api.Styles;

namespace JobRadar.Api.Tests.Styles;

/// <summary>
/// /sources (#352, #364): every new source is a board, so the setup button in .form-actions is always the form's
/// primary action and no rule depends on a Website radio. The served sources.css is read as text, one selector at a time.
/// </summary>
public sealed partial class SourcesStylesheetTests
{
    [Fact]
    public void NoRuleHidesTheBoardSetupButtonOrItsHint()
    {
        var hiding = HidingSelectors();

        Assert.DoesNotContain(hiding, s => s.Contains(".btn-setup", StringComparison.Ordinal));
        Assert.DoesNotContain(hiding, s => s.Contains(".setup-hint", StringComparison.Ordinal));
    }

    [Fact]
    public void NoRuleDependsOnAWebsiteRadioAndTheAddressRowIsNeverHidden()
    {
        var css = Comments().Replace(SourcesCss(), string.Empty);

        Assert.DoesNotContain("name=\"Website\"", css, StringComparison.Ordinal);
        Assert.DoesNotContain(HidingSelectors(), s => s.Contains("address", StringComparison.Ordinal));
    }

    [Fact]
    public void TheNewFilterCheckRowGivesWayToTheSetupButtonAndTheNewFilterShowsOnlyWhenPicked()
    {
        var hiding = HidingSelectors();

        Assert.Contains(".source-form .new-filter .check-row", hiding);
        Assert.Contains(".source-form:has(#choice-new:not(:checked)) .new-filter", hiding);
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
