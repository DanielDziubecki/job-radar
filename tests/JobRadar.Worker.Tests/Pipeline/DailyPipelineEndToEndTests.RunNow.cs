using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// M1-T9: a run-now of one managed source through the real pipeline: only that source is read, only its offers are
/// judged, extracted and ranked, and no digest is recorded.
/// </summary>
public sealed partial class DailyPipelineEndToEndTests
{
    private static readonly SourceCriteria RunNowCriteria = new([new SourceCriterion("c1", SourceCriterionKind.Contract, "A B2B contract")]);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowJudgesAndExtractsOnlyTheRequestedSourcesOffersDropsAClearlyFailingOneAndRecordsNoDigest()
    {
        var judge = new RunNowJudge().Fails("synthetic-a02");
        var arranged = await ArrangeRunNowAsync(judge);
        var run = arranged.Run;
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var other = await SeedManagedOfferAsync(context, arranged.B.ArchiveKey, "b01", RunNowPayload("b01"), DateTimeOffset.UtcNow);
        var configured = await SeedManagedOfferAsync(context, "fixture", "synthetic-001", RunNowPayload("001"), DateTimeOffset.UtcNow);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow, RunNowOptions(arranged.A), CancellationToken.None);

        // Only A was read: B and the configured Fixture source were not.
        Assert.Equal([arranged.A.Url], arranged.Board.Fetches.Select(f => f.Url));
        Assert.Empty(arranged.Fixture.Fetches);
        var a = await context.RawOffers.AsNoTracking().Where(r => r.Source == arranged.A.ArchiveKey).OrderBy(r => r.ExternalId).ToListAsync();
        Assert.Equal(["a01", "a02"], a.Select(r => r.ExternalId));

        // AC2: nothing outside A's key was judged or extracted.
        var checkedIds = await context.OfferCriteriaChecks.AsNoTracking().Select(c => c.RawOfferId).ToListAsync();
        var extractedIds = await context.OfferExtractions.AsNoTracking().Select(e => e.RawOfferId).ToListAsync();
        Assert.DoesNotContain(other.Id, checkedIds.Concat(extractedIds));
        Assert.DoesNotContain(configured.Id, checkedIds.Concat(extractedIds));
        Assert.All(judge.Calls, text => Assert.Contains("synthetic-a0", text, StringComparison.Ordinal));
        Assert.Empty(run.Extraction.CallsFor("synthetic-b01"));
        Assert.Empty(run.Extraction.CallsFor("synthetic-001"));

        // AC3: the clearly failing offer is dropped before extraction; the meeting one is extracted.
        var dropped = await context.OfferCriteriaChecks.AsNoTracking().SingleAsync(c => c.RawOfferId == a[1].Id);
        Assert.Equal(CriteriaCheckOutcome.Dropped, dropped.Outcome);
        Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == a[1].Id));
        Assert.Empty(run.Extraction.CallsFor("synthetic-a02"));
        Assert.Single(run.Extraction.CallsFor("synthetic-a01"));
        Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == a[0].Id));

        // AC5: a preview: no digest rows, no delivery.
        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ranking].Status);
        Assert.Equal((PipelineStageStatus.Skipped, DailyPipeline.PreviewReason), (summary[PipelineStage.Digest].Status, summary[PipelineStage.Digest].SkipReason));
        Assert.Equal((PipelineStageStatus.Skipped, DailyPipeline.PreviewReason), (summary[PipelineStage.Delivery].Status, summary[PipelineStage.Delivery].SkipReason));
        Assert.Equal(0, await context.Digests.CountAsync());
        Assert.Equal(0, await context.DigestItems.CountAsync());
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowScoresOnlyCanonicalOffersOfTheRequestedSourceAndUsesTheFallbackInputWithoutACostApproval()
    {
        var arranged = await ArrangeRunNowAsync(new RunNowJudge(), realFixture: true);
        var run = arranged.Run;
        // Offers of the configured Fixture source, ingested, extracted and grouped earlier, waiting for a score.
        await run.Host.Services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);
        await run.Host.Services.GetRequiredService<Core.Extraction.IExtractionJob>().RunAsync(CancellationToken.None);
        await run.Host.Services.GetRequiredService<Core.Deduplication.IDeduplicationJob>().RunAsync(CancellationToken.None);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var waiting = await context.Offers.AsNoTracking()
            .Where(o => context.RawOffers.Any(r => r.Id == o.RawOfferId && r.Source == "fixture")).Select(o => o.Id).ToListAsync();
        Assert.Equal(3, waiting.Count);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow, RunNowOptions(arranged.A), CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ranking].Status);
        var scored = await context.OfferScores.AsNoTracking().Select(s => s.OfferId).ToListAsync();
        var own = await context.Offers.AsNoTracking()
            .Where(o => context.RawOffers.Any(r => r.Id == o.RawOfferId && r.Source == arranged.A.ArchiveKey)).Select(o => o.Id).ToListAsync();
        Assert.Equal(2, own.Count);
        Assert.Equal(own.Order(), scored.Order());
        Assert.Empty(run.Ranking.CallsFor("synthetic-001"));
        Assert.Empty(run.Ranking.CallsFor("synthetic-002"));
        Assert.Empty(run.Ranking.CallsFor("synthetic-003"));
        Assert.NotEmpty(run.Ranking.CallsFor("synthetic-a01"));
        // AC9: the snapshot comes from the same source as a scheduled run's: without an approval, no CV.
        Assert.Equal(RankingInputMode.Fallback, summary.RankingInputMode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowRecordsAnOversizedOfferAsInputTooLargeAndAMissingExtractionModelFailsExtractionAsAScheduledRunDoes()
    {
        var arranged = await ArrangeRunNowAsync(new RunNowJudge());
        var run = arranged.Run;
        run.Extraction.On("synthetic-a01", ScriptedAnswer.Throw(new LlmInputTooLargeException(LlmSteps.Extraction, LlmLimits.MaxInputTokensSetting(LlmSteps.Extraction))));
        run.Extraction.On("synthetic-a02", ScriptedAnswer.Throw(new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.Extraction), "is blank")));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow, RunNowOptions(arranged.A), CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Extraction].Status);
        Assert.Equal(nameof(LlmNotConfiguredException), summary[PipelineStage.Extraction].ErrorType);
        Assert.All(summary.Stages.Skip(2), stage => Assert.Equal(PipelineStageStatus.NotRun, stage.Status));
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var big = await context.RawOffers.AsNoTracking().SingleAsync(r => r.Source == arranged.A.ArchiveKey && r.ExternalId == "a01");
        var extraction = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == big.Id);
        Assert.Equal((ExtractionStatus.Failed, LlmInputTooLargeException.ReasonCode), (extraction.Status, extraction.FailureReason));
        Assert.Equal(0, await context.OfferScores.CountAsync());
    }

    private static PipelineRunOptions RunNowOptions(OfferSource source) => new(Preview: true) { ManagedSourceKey = source.ArchiveKey };

    // ---- #365 AC6: the scoped run of a retired key reads nothing and fails nothing ---------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScopedRunOfAJustJoinItKeyFetchesNothingFailsNothingAndLeavesItsLastResult()
    {
        var justJoinIt = new ManagedFactory(OfferSource.JustJoinItKind, _ => [SourceItem.Fetched(new SourceOffer("j01", RunNowPayload("j01")))]);
        var run = await ArrangeAsync(sourceEnabled: false, sourceFactories: [justJoinIt]);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var legacy = await store.AddAsync("Legacy JustJoinIt", OfferSource.JustJoinItKind, "https://justjoin.example.test/", null, true, CancellationToken.None);
        var previous = new OfferSourceFetchResult(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 3, null);
        await store.RecordFetchResultAsync(legacy.ArchiveKey, previous, CancellationToken.None);

        var summary = await run.Host.Services.GetRequiredService<IIngestionJob>().RunManagedSourceAsync(legacy.ArchiveKey, CancellationToken.None);

        Assert.Empty(summary.Sources);
        Assert.DoesNotContain(summary.Sources, s => s.SourceFailed);
        Assert.Empty(justJoinIt.Creates);
        Assert.Empty(justJoinIt.Fetches);
        await using var readBack = PostgresContainerFixture.NewContext(run.Database);
        var after = Assert.IsType<OfferSource>(await new OfferSourceStore(readBack).FindAsync(legacy.Id, CancellationToken.None));
        Assert.Equal(previous, new OfferSourceFetchResult(after.LastRunAt.GetValueOrDefault(), after.LastStatus.GetValueOrDefault(), after.OffersRead.GetValueOrDefault(), after.FailureReason));
        Assert.False(await readBack.RawOffers.AnyAsync(r => r.Source == legacy.ArchiveKey));
    }

    private static string RunNowPayload(string id) =>
        $$"""{"externalId":"{{id}}","url":"https://example.test/offers/synthetic-{{id}}","content":"Synthetic offer synthetic-{{id}}"}""";

    private sealed record RunNowArrangement(ArrangedRun Run, OfferSource A, OfferSource B, ManagedFactoryHandle Board, ManagedFactoryHandle Fixture);

    private sealed record ManagedFactoryHandle(List<OfferSourceSettings> Fetches);

    /// <summary>
    /// Managed Board sources A and B (both with criteria), the configured Fixture source enabled, a fictional
    /// profile and scripted extraction and ranking answers for A's two offers (a01, a02).
    /// </summary>
    private async Task<RunNowArrangement> ArrangeRunNowAsync(RunNowJudge judge, bool realFixture = false)
    {
        static IEnumerable<SourceItem> Fetch(OfferSourceSettings settings) =>
            settings.Url == "https://a.example.test/"
                ? [SourceItem.Fetched(new SourceOffer("a01", RunNowPayload("a01"))), SourceItem.Fetched(new SourceOffer("a02", RunNowPayload("a02")))]
                : [SourceItem.Fetched(new SourceOffer("b02", RunNowPayload("b02")))];

        var board = new ManagedFactory(OfferSource.BoardKind, Fetch);
        var fixture = new ManagedFactory(FixtureOfferSource.KindName, _ => []);
        var run = await ArrangeAsync(sourceFactories: realFixture ? [board] : [board, fixture], configureServices: services =>
        {
            services.AddSingleton<ICriteriaJudge>(judge);
            if (realFixture)
            {
                services.AddSingleton<IOfferSourceFactory, FixtureOfferSourceFactory>();
            }
        });
        foreach (var id in new[] { "a01", "a02", "b01", "b02" })
        {
            run.Extraction.On($"synthetic-{id}", ScriptedAnswer.Reply(ExtractionAnswer(id), ExtractionCostPerCall));
            run.Ranking.On($"synthetic-{id}", ScriptedAnswer.Reply(RankingAnswer(60, $"Synthetic reason {id}.", []), RankingCostPerCall));
        }

        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var a = await store.AddAsync("Board A", OfferSource.BoardKind, "https://a.example.test/", null, RunNowCriteria.ToJson(), BoardPlan, true, CancellationToken.None);
        var b = await store.AddAsync("Board B", OfferSource.BoardKind, "https://b.example.test/", null, RunNowCriteria.ToJson(), BoardPlan, true, CancellationToken.None);
        return new RunNowArrangement(run, a, b, new ManagedFactoryHandle(board.Fetches), new ManagedFactoryHandle(fixture.Fetches));
    }

    /// <summary>A criteria judge that answers 'meets' unless the offer carries a marker scripted to fail with high probability.</summary>
    private sealed class RunNowJudge : ICriteriaJudge
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _calls = new();
        private readonly List<string> _failing = [];

        public IReadOnlyList<string> Calls => [.. _calls];

        public RunNowJudge Fails(string marker)
        {
            _failing.Add(marker);
            return this;
        }

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _calls.Enqueue(offerText);
            var fails = _failing.Any(m => offerText.Contains(m, StringComparison.Ordinal));
            var verdict = fails
                ? new CriterionVerdict("c1", CriterionVerdictStatus.Answered, CriterionAnswer.Fails, new CriterionProbabilities(0.02, 0.97, 0.01))
                : new CriterionVerdict("c1", CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.97, 0.02, 0.01));
            return Task.FromResult(new CriteriaJudgment([verdict], 0.00001m, null));
        }
    }
}
