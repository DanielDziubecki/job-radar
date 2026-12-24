using System.Text.Json;

namespace JobRadar.Worker.Tests.BoardCheck;

/// <summary>
/// No host of the owner's boards (the board-check data file, #417) is named in production code under <c>src/</c>: the
/// setup must work for boards it has never seen. The only exceptions are the legacy justjoin.it kind's display labels
/// and comments (#365/#366), listed by file.
/// </summary>
public sealed class BoardHostsNotInSrcTests
{
    private static readonly string Root = FindRepoRoot();
    private static readonly string DataFile = Path.Combine(Root, "src", "JobRadar.Worker", "BoardCheck", "boards.json");

    /// <summary>(file relative to the repo root, host) pairs that are allowed: mentions of the legacy kinds.</summary>
    private static readonly HashSet<(string File, string Host)> LegacyMentions =
    [
        ("src/JobRadar.Api/Pages/_SourceKind.cshtml", "justjoin.it"),
        ("src/JobRadar.Api/Pages/Filters.cshtml", "justjoin.it"),
        ("src/JobRadar.Api/Pages/Sources.cshtml.cs", "justjoin.it"),
        ("src/JobRadar.Core/Storage/OfferSource.cs", "justjoin.it"),
        ("src/JobRadar.Core/Ingestion/SourceFilterParser.cs", "justjoin.it"),
    ];

    [Fact]
    public void NoBoardHostFromTheDataFileAppearsUnderSrcOutsideTheDataFileAndTheLegacyMentions()
    {
        var hits = Scan(Path.Combine(Root, "src"), HostsOfDataFile(), DataFile)
            .Select(h => (File: Relative(h.File), h.Host))
            .Where(h => !LegacyMentions.Contains(h))
            .Select(h => $"{h.File}: {h.Host}")
            .ToList();

        Assert.True(hits.Count == 0, "Board hosts named under src/: " + string.Join("; ", hits));
    }

    [Fact]
    public void TheScanReportsAFileThatNamesABoardHostInAnyLetterCase()
    {
        var folder = Directory.CreateTempSubdirectory("board-hosts-").FullName;
        try
        {
            var file = Path.Combine(folder, "Board.cs");
            File.WriteAllText(file, "// reads RemoteOK.com\n");
            File.WriteAllText(Path.Combine(folder, "Other.cs"), "// nothing here\n");

            var hits = Scan(folder, ["remoteok.com", "djinni.co"], excludedFile: null);

            Assert.Equal([(file, "remoteok.com")], hits);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheHostsAreReadFromTheDataFileLowerCaseWithoutWww()
    {
        var hosts = HostsOfDataFile();

        Assert.Equal(18, hosts.Count);
        Assert.Contains("remoteok.com", hosts);
        Assert.All(hosts, h => Assert.False(h.StartsWith("www.", StringComparison.Ordinal), h));
        Assert.All(hosts, h => Assert.Equal(h.ToLowerInvariant(), h));
    }

    private static List<string> HostsOfDataFile()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(DataFile));
        return document.RootElement.EnumerateArray()
            .Select(e => new Uri(e.GetProperty("address").GetString()!).Host.ToLowerInvariant())
            .Select(h => h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : h)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Every (file, host) where a file under <paramref name="folder"/> (no bin/ or obj/) contains the host, ignoring case.</summary>
    private static List<(string File, string Host)> Scan(string folder, IReadOnlyList<string> hosts, string? excludedFile)
    {
        var hits = new List<(string, string)>();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var parts = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(p => p is "bin" or "obj")
                || (excludedFile is not null && string.Equals(Path.GetFullPath(file), Path.GetFullPath(excludedFile), StringComparison.Ordinal)))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            hits.AddRange(hosts.Where(h => text.Contains(h, StringComparison.OrdinalIgnoreCase)).Select(h => (file, h)));
        }

        return hits;
    }

    private static string Relative(string file) => Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');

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
}
