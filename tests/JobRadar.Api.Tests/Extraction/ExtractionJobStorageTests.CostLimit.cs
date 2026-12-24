using System.Globalization;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Extraction;

/// <summary>The per-run spending limit Extraction:MaxUsdPerRun over judge and extraction calls in flight together (#430).</summary>
public sealed partial class ExtractionJobStorageTests
{
    /// <summary>One extraction attempt's full-limit bound under <see cref="CostLimitSettings"/>: 1,000 in + 1,000 out tokens at 1 USD per million.</summary>
    private const decimal ExtractionBound = 0.002m;

    /// <summary>One judge call's full-limit bound under <see cref="CostLimitSettings"/>: 500 in + 500 out tokens at 1 USD per million.</summary>
    private const decimal JudgeBound = 0.001m;

    /// <summary>
    /// Settings whose declared prices make one extraction attempt cost at most <see cref="ExtractionBound"/> and one judge
    /// call at most <see cref="JudgeBound"/>, with the run limit <paramref name="maxUsdPerRun"/> and <paramref name="maxParallel"/> slots.
    /// </summary>
    private static Dictionary<string, string?> CostLimitSettings(decimal maxUsdPerRun, int maxParallel) => new()
    {
        ["Extraction:MaxUsdPerRun"] = maxUsdPerRun.ToString(CultureInfo.InvariantCulture),
        ["Extraction:MaxParallel"] = maxParallel.ToString(CultureInfo.InvariantCulture),
        ["Llm:Steps:Extraction:Model"] = "test-vendor/extract-model",
        ["Llm:Limits:Extraction:MaxInputTokens"] = "1000",
        ["Llm:Limits:Extraction:MaxOutputTokens"] = "1000",
        ["Llm:Steps:CriteriaJudge:Model"] = "test-vendor/judge-model",
        ["Llm:Limits:CriteriaJudge:MaxInputTokens"] = "500",
        ["Llm:Limits:CriteriaJudge:MaxOutputTokens"] = "500",
        ["CostProjection:Prices:0:Model"] = "test-vendor/extract-model",
        ["CostProjection:Prices:0:InputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:0:OutputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:0:RequestOverheadTokens"] = "0",
        ["CostProjection:Prices:0:RequestUsd"] = "0",
        ["CostProjection:Prices:0:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:0:Coverage"] = "all-charges",
        ["CostProjection:Prices:1:Model"] = "test-vendor/judge-model",
        ["CostProjection:Prices:1:InputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:1:OutputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:1:RequestOverheadTokens"] = "0",
        ["CostProjection:Prices:1:RequestUsd"] = "0",
        ["CostProjection:Prices:1:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:1:Coverage"] = "all-charges",
    };

    private static CriteriaJudgment MeetsBothAt(decimal cost) => new([Meets("c1", 0.9), Meets("c2", 0.9)], cost, null);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWhoseLimitAllowsThreeCallsMakesAtMostThreeEvenWhenAllAreReleasedAtOnceAndTheRestStaysDue()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, criteria: null);
        var gate = new CallGate();
        var model = new ScriptedChatClient();
        var seeded = new List<Seeded>();
        for (var i = 0; i < 8; i++)
        {
            var offer = await SeedAsync(db, $"limit-{i}", source: key);
            seeded.Add(offer);
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        await using var services = BuildServices(db, new GatedChatClient(model, gate), extraSettings: CostLimitSettings(3 * ExtractionBound, maxParallel: 4));

        var run = services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        await gate.WaitForInFlightAsync(3, GateTimeout);
        await Task.Delay(200);
        while (gate.ReleaseOne())
        {
        }

        await gate.ReleaseOneByOneUntilAsync(run, GateTimeout);
        var summary = await run;

        Assert.Equal(3, gate.Entered);
        Assert.True(summary.TotalCostUsd <= 3 * ExtractionBound, $"{summary.TotalCostUsd} USD was spent.");
        Assert.Equal((3, 3, 5), (summary.Processed, summary.Succeeded, summary.NotStarted));
        Assert.Equal(ExtractionJob.RunCostLimitStopReason, summary.StopReason);
        await using var context = PostgresContainerFixture.NewContext(db);
        var extracted = await context.OfferExtractions.AsNoTracking().Select(e => e.RawOfferId).ToListAsync();
        Assert.Equal(3, extracted.Count);
        Assert.Equal(3, await context.Offers.CountAsync());
        Assert.All(seeded.Where(o => !extracted.Contains(o.Id)), o => Assert.False(context.Offers.Any(x => x.RawOfferId == o.Id)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheNextRunStartsFromZeroSpendAndReadsTheOffersTheStoppedRunDidNotStart()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var model = new ScriptedChatClient();
        var seeded = new List<Seeded>();
        for (var i = 0; i < 5; i++)
        {
            var offer = await SeedAsync(db, $"again-{i}");
            seeded.Add(offer);
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        var settings = CostLimitSettings(3 * ExtractionBound, maxParallel: 3);
        await using (var first = BuildServices(db, model, extraSettings: settings))
        {
            var stopped = await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            Assert.Equal((3, 2, ExtractionJob.RunCostLimitStopReason), (stopped.Succeeded, stopped.NotStarted, stopped.StopReason));
        }

        await using var second = BuildServices(db, model, extraSettings: settings);
        var summary = await second.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((2, 2, 3, 0), (summary.Processed, summary.Succeeded, summary.Skipped, summary.NotStarted));
        Assert.Null(summary.StopReason);
        Assert.Equal(2 * ExtractionBound, summary.TotalCostUsd);
        await using var context = PostgresContainerFixture.NewContext(db);
        foreach (var offer in seeded)
        {
            Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == offer.Id));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task JudgeAndExtractionCallsShareOneLimitAndNoCallStartsOnceItsReservationDoesNotFit()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var judge = new FakeCriteriaJudge();
        var model = new ScriptedChatClient();
        for (var i = 0; i < 6; i++)
        {
            var offer = await SeedAsync(db, $"shared-{i}", source: key);
            judge.On(offer.Marker, _ => MeetsBothAt(JudgeBound));
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        // Two offers judged and extracted (0.006) plus one more judge call (0.001); its extraction would go over.
        var limit = (2 * (JudgeBound + ExtractionBound)) + JudgeBound;
        await using var services = BuildServices(db, model, judge: judge, extraSettings: CostLimitSettings(limit, maxParallel: 3));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.True(summary.TotalCostUsd <= limit, $"{summary.TotalCostUsd} USD was spent.");
        Assert.Equal((judge.Calls.Count * JudgeBound) + (model.Calls.Count * ExtractionBound), summary.TotalCostUsd);
        Assert.Equal(judge.Calls.Count * JudgeBound, summary.CriteriaJudgeCostUsd);
        Assert.True(summary.NotStarted > 0);
        Assert.Equal(6, summary.Succeeded + summary.NotStarted);
        Assert.Equal(ExtractionJob.RunCostLimitStopReason, summary.StopReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedExtractionCallReleasesItsReservationSoTheRunStillStartsTheCallsThatFit()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var failing = await SeedAsync(db, "failing");
        var model = new ScriptedChatClient().On(failing.Marker, ScriptedAnswer.Throw(new LlmRequestFailedException(502, "error status")));
        for (var i = 0; i < 3; i++)
        {
            var offer = await SeedAsync(db, $"after-failure-{i}");
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        await using var services = BuildServices(db, model, extraSettings: CostLimitSettings(2 * ExtractionBound, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((2, 1, 1), (summary.Succeeded, summary.Deferred, summary.NotStarted));
        Assert.Equal(2 * ExtractionBound, summary.TotalCostUsd);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedJudgeCallReleasesItsReservationSoTheRunStillStartsTheCallsThatFit()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var unreachable = await SeedAsync(db, "judge-unreachable", source: key);
        var judge = new FakeCriteriaJudge().On(unreachable.Marker, _ => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable));
        var model = new ScriptedChatClient().On(unreachable.Marker, ScriptedAnswer.Reply(Answer(unreachable, "Unjudged").ToJsonString(), (double)ExtractionBound));
        for (var i = 0; i < 2; i++)
        {
            var offer = await SeedAsync(db, $"judged-after-{i}", source: key);
            judge.On(offer.Marker, _ => MeetsBothAt(JudgeBound));
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        // The failed judge call (0), its extraction, then one judged and extracted offer: exactly the limit.
        var limit = JudgeBound + (2 * ExtractionBound);
        await using var services = BuildServices(db, model, judge: judge, extraSettings: CostLimitSettings(limit, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((2, 1, 1), (summary.Succeeded, summary.CriteriaNotChecked, summary.NotStarted));
        Assert.Equal(limit, summary.TotalCostUsd);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunBelowItsLimitHasNoStopReasonAndNoOfferNotStarted()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var model = new ScriptedChatClient();
        for (var i = 0; i < 3; i++)
        {
            var offer = await SeedAsync(db, $"below-{i}");
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        await using var services = BuildServices(db, model, extraSettings: CostLimitSettings(1m, maxParallel: 3));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((3, 3, 0), (summary.Processed, summary.Succeeded, summary.NotStarted));
        Assert.Null(summary.StopReason);
        Assert.Equal(3 * ExtractionBound, summary.TotalCostUsd);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStoppedRunMarksOnlyTheManagedSourcesWithOffersItDidNotStart()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var readKey = await SeedSourceAsync(db, criteria: null);
        var stoppedKey = await SeedSourceAsync(db, criteria: null);
        var model = new ScriptedChatClient();
        foreach (var (key, label) in new[] { (readKey, "read"), (stoppedKey, "stopped-a"), (stoppedKey, "stopped-b") })
        {
            var offer = await SeedAsync(db, label, source: key);
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, label).ToJsonString(), (double)ExtractionBound));
        }

        await using var services = BuildServices(db, model, extraSettings: CostLimitSettings(ExtractionBound, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((1, 2), (summary.Succeeded, summary.NotStarted));
        await using var context = PostgresContainerFixture.NewContext(db);
        var reasons = await context.OfferSources.AsNoTracking().ToDictionaryAsync(s => s.ArchiveKey, s => s.FailureReason);
        Assert.Null(reasons[readKey]);
        Assert.Equal(OfferSource.RunCostLimitReason, reasons[stoppedKey]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRunSummaryLogOfAStoppedRunCarriesTheStopReasonTheOffersNotStartedTheCostAndTheLimitAndNoOfferText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var model = new ScriptedChatClient();
        var markers = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var offer = await SeedAsync(db, $"logged-{i}");
            markers.Add(offer.Marker);
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString(), (double)ExtractionBound));
        }

        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, model, logs: logs, extraSettings: CostLimitSettings(ExtractionBound, maxParallel: 1));

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "StopReason"));
        var state = info.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.StartsWith("Extraction run:", info.Message, StringComparison.Ordinal);
        Assert.Equal(ExtractionJob.RunCostLimitStopReason, state["StopReason"]);
        Assert.Equal(2, state["NotStarted"]);
        Assert.Equal(ExtractionBound, state["TotalCostUsd"]);
        Assert.Equal(ExtractionBound, state["MaxUsdPerRun"]);
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.All(markers, m => Assert.DoesNotContain(m, text, StringComparison.Ordinal))));
    }
}
