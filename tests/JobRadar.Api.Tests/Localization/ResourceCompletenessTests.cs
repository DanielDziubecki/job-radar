using System.Xml.Linq;

namespace JobRadar.Api.Tests.Localization;

/// <summary>
/// Every English (neutral) resource under src/JobRadar.Api/Resources has a Polish (<c>.pl.resx</c>) sibling with a
/// non-empty value for each of its keys. Only keys are compared: an English literal that never became a key is not
/// caught here; each translated page's own tests check that its English texts are gone under Polish.
/// </summary>
public sealed class ResourceCompletenessTests
{
    [Fact]
    public void EveryEnglishResourceKeyHasANonEmptyPolishValue()
    {
        var folder = Path.Combine(FindRepoRoot(), "src", "JobRadar.Api", "Resources");
        Assert.True(Directory.Exists(folder), $"{folder} is missing");
        Assert.NotEmpty(NeutralFiles(folder));

        var problems = MissingPolish(folder);

        Assert.True(problems.Count == 0, "Missing Polish resources:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void AMissingOrBlankPolishEntryAndAMissingPolishFileAreEachReportedByFileAndKey()
    {
        var folder = Directory.CreateTempSubdirectory("resx-completeness-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "Pages"));
            WriteResx(Path.Combine(folder, "Pages", "Home.resx"), ("Title", "Home"), ("Removed", "Gone in Polish"), ("Blank", "Blank in Polish"));
            WriteResx(Path.Combine(folder, "Pages", "Home.pl.resx"), ("Title", "Strona główna"), ("Blank", "  "));
            WriteResx(Path.Combine(folder, "Orphan.resx"), ("Only", "English only"));
            WriteResx(Path.Combine(folder, "Complete.resx"), ("Done", "Done"));
            WriteResx(Path.Combine(folder, "Complete.pl.resx"), ("Done", "Gotowe"));

            var problems = MissingPolish(folder);

            Assert.Equal(
                [
                    "Orphan.resx: no Orphan.pl.resx",
                    $"Pages{Path.DirectorySeparatorChar}Home.resx: key 'Blank' has no Polish value",
                    $"Pages{Path.DirectorySeparatorChar}Home.resx: key 'Removed' has no Polish value",
                ],
                problems);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>One line per neutral file without a Polish sibling and per key without a non-empty Polish value.</summary>
    private static List<string> MissingPolish(string folder)
    {
        var problems = new List<string>();
        foreach (var neutral in NeutralFiles(folder))
        {
            var relative = Path.GetRelativePath(folder, neutral);
            var polish = Path.ChangeExtension(neutral, ".pl.resx");
            if (!File.Exists(polish))
            {
                problems.Add($"{relative}: no {Path.GetFileName(polish)}");
                continue;
            }

            var translated = Entries(polish);
            foreach (var key in Entries(neutral).Keys.Order(StringComparer.Ordinal))
            {
                if (!translated.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    problems.Add($"{relative}: key '{key}' has no Polish value");
                }
            }
        }

        return problems;
    }

    /// <summary>The neutral .resx files: no culture suffix such as <c>.pl</c> before the extension.</summary>
    private static List<string> NeutralFiles(string folder) =>
        Directory.GetFiles(folder, "*.resx", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileNameWithoutExtension(f).Contains('.', StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static Dictionary<string, string> Entries(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static void WriteResx(string path, params (string Key, string Value)[] entries) =>
        new XDocument(new XElement("root", entries.Select(e => new XElement("data", new XAttribute("name", e.Key), new XElement("value", e.Value)))))
            .Save(path);

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (JobRadar.slnx) was not found.");
    }
}
