using System.Globalization;
using System.Text.RegularExpressions;

namespace JobRadar.Worker.Tests.Docs;

/// <summary>
/// The feature maps (<c>docs/features</c>) point at files and tests that exist, stay short and are listed in the index.
/// Whether a sentence is still true is for the PR that changes the code; see <c>docs/features/README.md</c>.
/// </summary>
public sealed partial class FeatureMapTests
{
    private const int MaxLines = 45;
    private static readonly string[] Sections = ["## Role", "## How to get there", "## How to verify", "## Keep in mind"];
    private static readonly string[] PathFields = ["code", "tests", "docs"];
    private static readonly string[] CodeFolders = ["src", "tests"];
    private static readonly string Root = FindRepoRoot();
    private static readonly string Folder = Path.Combine(Root, "docs", "features");

    public static TheoryData<string> Maps() =>
        new(Directory.GetFiles(Folder, "*.md").Select(f => Path.GetFileName(f)).Where(f => f != "README.md").Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Maps))]
    public void AMapHasItsFrontmatterAndSectionsStaysShortAndIsInTheIndex(string map)
    {
        var lines = File.ReadAllLines(Path.Combine(Folder, map));
        var fields = Frontmatter(lines);

        Assert.Equal(Path.GetFileNameWithoutExtension(map), fields["area"]);
        Assert.NotEmpty(Items(fields["code"]));
        Assert.NotEmpty(Items(fields["tests"]));
        Assert.NotEmpty(Items(fields["tickets"]));
        Assert.True(DateOnly.TryParseExact(fields["verified"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _), $"{map}: verified is not a date");
        Assert.Equal(Sections, lines.Where(l => l.StartsWith("## ", StringComparison.Ordinal)));
        Assert.True(lines.Length <= MaxLines, $"{map} has {lines.Length} lines; the limit is {MaxLines}. Link to a guide instead.");
        Assert.Contains($"({map})", File.ReadAllText(Path.Combine(Folder, "README.md")), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Maps))]
    public void EveryPathLinkAndTestClassAMapNamesExists(string map)
    {
        var lines = File.ReadAllLines(Path.Combine(Folder, map));
        var fields = Frontmatter(lines);
        var paths = PathFields.SelectMany(key => Items(fields[key]))
            .Where(path => !Exists(Path.Combine(Root, path)));

        Assert.Empty(paths);
        Assert.Empty(MissingReferences(string.Join('\n', lines)));
    }

    [Fact]
    public void EveryLinkInTheIndexExistsAndAgentsMdPointsToIt()
    {
        Assert.Empty(MissingReferences(File.ReadAllText(Path.Combine(Folder, "README.md"))));
        Assert.Contains("docs/features/README.md", File.ReadAllText(Path.Combine(Root, "AGENTS.md")), StringComparison.Ordinal);
    }

    /// <summary>Relative links whose target is gone, and <c>`SomethingTests`</c> or <c>`File.cs`</c> names no file has.</summary>
    private static List<string> MissingReferences(string text)
    {
        var links = Link().Matches(text).Select(m => m.Groups[1].Value).Where(link => !Exists(Path.Combine(Folder, link)));
        var files = CodeFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs", SearchOption.AllDirectories))
            .Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.Ordinal);
        var names = CodeName().Matches(text).Select(m => m.Groups[1].Value)
            .Where(name => !files.Contains(name.EndsWith(".cs", StringComparison.Ordinal) ? name : name + ".cs"));
        return [.. links, .. names];
    }

    private static Dictionary<string, string> Frontmatter(string[] lines)
    {
        Assert.Equal("---", lines[0]);
        var end = Array.IndexOf(lines, "---", 1);
        Assert.True(end > 0, "the frontmatter is not closed");
        return lines[1..end].Select(l => l.Split(':', 2)).ToDictionary(p => p[0], p => p[1].Trim(), StringComparer.Ordinal);
    }

    private static string[] Items(string list) =>
        list.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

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

    [GeneratedRegex(@"\]\((?!https?:)([^)#]+)")]
    private static partial Regex Link();

    [GeneratedRegex(@"`([A-Z]\w*(?:Tests|\.cs))`")]
    private static partial Regex CodeName();
}
