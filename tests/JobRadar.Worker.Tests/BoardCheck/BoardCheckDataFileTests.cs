using JobRadar.Worker.BoardCheck;

namespace JobRadar.Worker.Tests.BoardCheck;

/// <summary>
/// The owner's board-check data file (#417): <c>src/JobRadar.Worker/BoardCheck/boards.json</c> loads through the
/// command's own parser, lists the 18 boards of #412 with their accepted outcomes, and ships in the worker's output.
/// </summary>
public sealed class BoardCheckDataFileTests
{
    private static readonly string Root = FindRepoRoot();
    private static readonly string SourceFile = Path.Combine(Root, "src", "JobRadar.Worker", "BoardCheck", "boards.json");

    [Fact]
    public void TheDataFileLoadsAndListsEighteenDistinctHttpsAddresses()
    {
        var arguments = BoardCheckCommand.Parse(["--file", SourceFile]);

        Assert.Null(arguments.RefusalReason);
        Assert.Equal(18, arguments.Entries.Count);
        Assert.All(arguments.Entries, e => Assert.Equal(Uri.UriSchemeHttps, e.Address.Scheme));
        Assert.Equal(18, arguments.Entries.Select(e => e.Address.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("remoteok.com", new[] { "plan:JsonApi" })]
    [InlineData("workingnomads.com", new[] { "plan" })]
    [InlineData("devitjobs.com", new[] { "no_offers", "no_listing_found", "plan" })]
    [InlineData("himalayas.app", new[] { "blocked", "plan", "test_read_failed" })]
    [InlineData("remoterocketship.com", new[] { "blocked" })]
    [InlineData("remoto.fyi", new[] { "sign_in_required" })]
    [InlineData("apply.g3infotech.app", new[] { "sign_in_required", "no_offers", "no_listing_found" })]
    public void ANamedBoardAcceptsExactlyItsExpectedOutcomes(string host, string[] accepted)
    {
        var entry = EntryFor(host);

        Assert.Equal(accepted.Order(StringComparer.Ordinal), entry.Accept.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WorkingNomadsExpectsTheRobotsWarningAndTheOtherBoardsExpectNoWarningList()
    {
        Assert.Equal(["robots_disallows_listing"], EntryFor("workingnomads.com").Warnings);
        Assert.All(Entries().Where(e => Host(e) != "workingnomads.com"), e => Assert.Null(e.Warnings));
    }

    [Fact]
    public void EveryBoardTheIssueDoesNotNameAcceptsOnlyAPlan()
    {
        string[] named = ["remoteok.com", "workingnomads.com", "devitjobs.com", "himalayas.app", "remoterocketship.com", "remoto.fyi", "apply.g3infotech.app"];

        var others = Entries().Where(e => !named.Contains(Host(e))).ToList();

        Assert.Equal(11, others.Count);
        Assert.All(others, e => Assert.Equal(["plan"], e.Accept));
    }

    [Fact]
    public void TheDataFileIsCopiedToTheOutputWhereTheCommandLooksByDefault()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, BoardCheckCommand.DefaultFile);

        Assert.True(File.Exists(copied), $"{copied} is missing from the build output");
        Assert.Equal(File.ReadAllBytes(SourceFile), File.ReadAllBytes(copied));
        Assert.Null(BoardCheckCommand.Parse([]).RefusalReason);
    }

    private static IReadOnlyList<BoardCheckCommand.Entry> Entries() => BoardCheckCommand.Parse(["--file", SourceFile]).Entries;

    private static BoardCheckCommand.Entry EntryFor(string host) => Assert.Single(Entries(), e => Host(e) == host);

    private static string Host(BoardCheckCommand.Entry entry)
    {
        var host = entry.Address.Host.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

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
