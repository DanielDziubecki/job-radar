using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Pipeline;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>#424: a scheduled run whose extraction stopped early on a streak of one failure code.</summary>
public sealed partial class DailyPipelineEndToEndTests
{
    private static Dictionary<string, string?> StopAfterFive() => new()
    {
        ["Extraction:StopAfterConsecutiveFailures"] = "5",
        ["Ingestion:UserAgent"] = "JobRadarScheduledTest/1.0",
    };

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScheduledRunStoppedByAStreakMarksOnlyTheManagedSourceInTheStreakFailedAndStillPublishesTheDigest()
    {
        var a = new ManagedFactory(OfferSource.RssKind, settings => settings.Url == "https://a.example.test/feed"
            ? [ManagedItem("a01"), ManagedItem("a02"), ManagedItem("a03")]
            : [ManagedItem("b01")]);
        var run = await ArrangeAsync(sourceFactories: [a], lastSettings: StopAfterFive(),
            configureServices: services => services.AddSingleton<IOfferSourceFactory, FixtureOfferSourceFactory>());
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var rowA = await store.AddAsync("Feed A", OfferSource.RssKind, "https://a.example.test/feed", null, true, CancellationToken.None);
        var rowB = await store.AddAsync("Feed B", OfferSource.RssKind, "https://b.example.test/feed", null, true, CancellationToken.None);
        // B's offer archived earlier and still due: the lowest id, so it is extracted first and succeeds.
        await SeedManagedOfferAsync(context, rowB.ArchiveKey, "b00", "{\"externalId\":\"b00\",\"url\":\"https://example.test/offers/b00\",\"content\":\"Synthetic offer synthetic-b00\"}", DateTimeOffset.UtcNow.AddDays(-1));
        run.Extraction.On("synthetic-b00", ScriptedAnswer.Reply(ExtractionAnswer("b00").Replace("synthetic-b00", "b00", StringComparison.Ordinal)));
        run.Ranking.On(Title("b00"), ScriptedAnswer.Reply(RankingAnswer(80, "Synthetic reason.", [])));
        // Then the configured fixture's three offers and A's offers all answer empty: 3 + 2 reach the threshold of 5.
        foreach (var marker in new[] { "synthetic-001", "synthetic-002", "synthetic-003", "synthetic-a01", "synthetic-a02", "synthetic-a03" })
        {
            run.Extraction.On(marker, ScriptedAnswer.Reply(""));
        }

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);

        Assert.NotNull(summary.ExtractionStop);
        Assert.Equal("answer_empty", summary.ExtractionStop.FailureCode);
        Assert.Equal(["fixture", rowA.ArchiveKey], summary.ExtractionStop.SourceKeys);
        Assert.Empty(run.Extraction.CallsFor("synthetic-a03"));
        Assert.Empty(run.Extraction.CallsFor("synthetic-b01"));
        var resultA = Assert.IsType<OfferSource>(await store.FindAsync(rowA.Id, CancellationToken.None));
        Assert.Equal((OfferSourceFetchStatus.Failed, DailyPipeline.ExtractionStoppedReason), (resultA.LastStatus, resultA.FailureReason));
        Assert.Equal((3, 3), (resultA.OffersRead, resultA.OffersSaved));
        var resultB = Assert.IsType<OfferSource>(await store.FindAsync(rowB.Id, CancellationToken.None));
        Assert.Equal((OfferSourceFetchStatus.Succeeded, (string?)null, 1), (resultB.LastStatus, resultB.FailureReason, resultB.OffersRead));
        Assert.All(summary.Stages.Take(4), stage => Assert.Equal(PipelineStageStatus.Succeeded, stage.Status));
        Assert.IsType<long>(summary.DigestId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AManagedSourceInTheStreakThatIngestionRecordedBoardUnreadableKeepsItsReason()
    {
        var board = new ManagedFactory(OfferSource.BoardKind, _ => throw new SourceFetchFailedException("http_status", 403));
        var run = await ArrangeAsync(sourceEnabled: false, sourceFactories: [board], lastSettings: StopAfterFive());
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var row = await store.AddAsync("Unreadable board", OfferSource.BoardKind, "https://board.example.test/jobs", null, null, BoardPlan, true, CancellationToken.None);
        for (var i = 1; i <= 6; i++)
        {
            var id = $"u{i:D2}";
            await SeedManagedOfferAsync(context, row.ArchiveKey, id, $"{{\"content\":\"Synthetic offer synthetic-{id}\"}}", DateTimeOffset.UtcNow.AddDays(-1));
            run.Extraction.On($"synthetic-{id}", ScriptedAnswer.Reply(""));
        }

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);

        Assert.Equal([row.ArchiveKey], summary.ExtractionStop?.SourceKeys);
        Assert.Empty(run.Extraction.CallsFor("synthetic-u06"));
        var result = Assert.IsType<OfferSource>(await store.FindAsync(row.Id, CancellationToken.None));
        Assert.Equal((OfferSourceFetchStatus.Failed, OfferSource.BoardUnreadableReason), (result.LastStatus, result.FailureReason));
        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Extraction].Status);
    }
}
