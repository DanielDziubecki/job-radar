using System.Text.RegularExpressions;

namespace JobRadar.Worker.Tests.Docs;

/// <summary>
/// The '## Styles' section of <c>docs/UI.md</c> names the stylesheets that exist in <c>src/JobRadar.Api/Styles</c>, and
/// AGENTS.md points to it. Old wording quoted from design briefs (a file named site.css) is written without backticks,
/// so only the backticked <c>`name.css`</c> names are checked.
/// </summary>
public sealed partial class UiStylesDocTests
{
    private static readonly string Root = FindRepoRoot();
    private static readonly string StylesFolder = Path.Combine(Root, "src", "JobRadar.Api", "Styles");

    [Fact]
    public void EveryStylesheetTheStylesSectionNamesExistsInStyles()
    {
        var named = NamedStylesheets(StylesSection());
        var missing = named.Where(name => !File.Exists(Path.Combine(StylesFolder, name))).ToList();

        Assert.NotEmpty(named);
        Assert.True(missing.Count == 0, $"docs/UI.md#styles names files that are not in src/JobRadar.Api/Styles: {string.Join(", ", missing)}");
    }

    [Fact]
    public void EveryStylesheetInStylesIsNamedInTheStylesSection()
    {
        var named = NamedStylesheets(StylesSection());
        var unlisted = Directory.GetFiles(StylesFolder, "*.css").Select(f => Path.GetFileName(f))
            .Where(name => !named.Contains(name)).Order(StringComparer.Ordinal).ToList();

        Assert.True(unlisted.Count == 0, $"docs/UI.md#styles doesn't name these stylesheets: {string.Join(", ", unlisted)}");
    }

    [Fact]
    public void AgentsMdPointsToTheStylesSection()
    {
        Assert.Contains("docs/UI.md#styles", File.ReadAllText(Path.Combine(Root, "AGENTS.md")), StringComparison.Ordinal);
    }

    /// <summary>The text from the '## Styles' heading of docs/UI.md up to the next '## ' heading.</summary>
    private static string StylesSection()
    {
        var lines = File.ReadAllLines(Path.Combine(Root, "docs", "UI.md"));
        var start = Array.IndexOf(lines, "## Styles");
        Assert.True(start >= 0, "docs/UI.md has no '## Styles' section");
        var section = lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal));
        return string.Join('\n', section);
    }

    private static HashSet<string> NamedStylesheets(string text) =>
        Stylesheet().Matches(text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("JobRadar.slnx not found above the test output directory");
    }

    [GeneratedRegex(@"`(?:Styles/)?([\w-]+\.css)`")]
    private static partial Regex Stylesheet();
}
