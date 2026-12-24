using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Extraction;

/// <summary>A run stops after Extraction:StopAfterConsecutiveFailures offers in a row failed with one code (#424).</summary>
public sealed partial class ExtractionJobStorageTests
{
    private static Dictionary<string, string?> StopAfter(int threshold, int? maxParallel = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Extraction:StopAfterConsecutiveFailures"] = threshold.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (maxParallel is { } parallel)
        {
            settings["Extraction:MaxParallel"] = parallel.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return settings;
    }

    private static async Task<List<Seeded>> SeedManyAsync(string connectionString, string label, int count, string source = Source)
    {
        var offers = new List<Seeded>();
        for (var i = 0; i < count; i++)
        {
            offers.Add(await SeedAsync(connectionString, $"{label}-{i}", source: source));
        }

        return offers;
    }

    private static async Task<OfferExtraction?> ExtractionOfAsync(string connectionString, long rawOfferId)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.OfferExtractions.AsNoTracking().SingleOrDefaultAsync(e => e.RawOfferId == rawOfferId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWhoseEveryAnswerIsEmptyStopsAfterTenOffersAndLeavesTheRestWithoutAnOutcome()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, criteria: null);
        var offers = await SeedManyAsync(db, "empty", 30, key);
        var fake = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(""));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var called = offers.Where(o => fake.CallsFor(o.Marker).Count > 0).ToList();
        Assert.Equal(10, called.Count);
        Assert.All(called, o => Assert.Equal(2, fake.CallsFor(o.Marker).Count));
        Assert.Equal(20, fake.Calls.Count);
        foreach (var offer in offers)
        {
            var outcome = await ExtractionOfAsync(db, offer.Id);
            if (called.Contains(offer))
            {
                Assert.Equal((ExtractionStatus.Failed, "answer_empty"), (outcome?.Status, outcome?.FailureReason));
            }
            else
            {
                Assert.Null(outcome);
            }
        }

        Assert.Equal((10, 0, 10), (summary.Processed, summary.Succeeded, summary.Failed));
        Assert.Equal("answer_empty", summary.StopFailureCode);
        Assert.Equal(20, summary.NotAttempted);
        Assert.Equal([key], summary.StopSourceKeys);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AfterAStoppedRunTheNextRunExtractsTheOffersNotAttemptedAndDoesNotCallTheFailedOnesAgain()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offers = await SeedManyAsync(db, "later", 30);
        var empty = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(""));
        // No empty-answer retries (M1-T3), so only the offers never attempted are due in the second run.
        var noRetries = new Dictionary<string, string?> { ["Extraction:MaxEmptyAnswerRetries"] = "0" };
        await using (var first = BuildServices(db, empty, maxAttempts: 1, extraSettings: noRetries))
        {
            Assert.Equal("answer_empty", (await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None)).StopFailureCode);
        }

        var failed = offers.Where(o => empty.CallsFor(o.Marker).Count > 0).ToList();
        var valid = new ScriptedChatClient();
        foreach (var offer in offers)
        {
            valid.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        }

        await using var services = BuildServices(db, valid, maxAttempts: 1, extraSettings: noRetries);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(10, failed.Count);
        Assert.Equal((20, 20), (summary.Processed, summary.Succeeded));
        Assert.All(failed, o => Assert.Empty(valid.CallsFor(o.Marker)));
        Assert.Null(summary.StopFailureCode);
        Assert.Equal(0, summary.NotAttempted);
        Assert.Empty(summary.StopSourceKeys);
        foreach (var offer in offers.Except(failed))
        {
            Assert.Equal(ExtractionStatus.Succeeded, (await ExtractionOfAsync(db, offer.Id))?.Status);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASuccessResetsTheStreakSoFailuresInterleavedWithSuccessesDoNotStopTheRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offers = await SeedManyAsync(db, "mixed", 30);
        var fake = new ScriptedChatClient();
        for (var i = 0; i < offers.Count; i++)
        {
            fake.On(offers[i].Marker, i % 5 == 4 ? ScriptedAnswer.Reply(Answer(offers[i], "Engineer").ToJsonString()) : ScriptedAnswer.Reply(""));
        }

        await using var services = BuildServices(db, fake, maxAttempts: 1, extraSettings: StopAfter(10, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.All(offers, o => Assert.Single(fake.CallsFor(o.Marker)));
        Assert.Equal((30, 6, 24), (summary.Processed, summary.Succeeded, summary.Failed));
        Assert.Null(summary.StopFailureCode);
        Assert.Equal(0, summary.NotAttempted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FailuresWithAlternatingCodesDoNotStopTheRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offers = await SeedManyAsync(db, "alternating", 30);
        var fake = new ScriptedChatClient();
        for (var i = 0; i < offers.Count; i++)
        {
            fake.On(offers[i].Marker, ScriptedAnswer.Reply(i % 2 == 0 ? "" : "this is not json"));
        }

        await using var services = BuildServices(db, fake, maxAttempts: 1, extraSettings: StopAfter(10, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.All(offers, o => Assert.Single(fake.CallsFor(o.Marker)));
        Assert.Equal((30, 30), (summary.Processed, summary.Failed));
        Assert.Null(summary.StopFailureCode);
        Assert.Equal(0, summary.NotAttempted);
        foreach (var offer in offers)
        {
            Assert.Equal(ExtractionStatus.Failed, (await ExtractionOfAsync(db, offer.Id))?.Status);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersDroppedByCriteriaDoNotCountTowardTheStreakNorBreakIt()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var before = await SeedManyAsync(db, "before", 9, key);
        var dropped = await SeedManyAsync(db, "dropped", 5, key);
        var after = await SeedManyAsync(db, "after", 5, key);
        var judge = new FakeCriteriaJudge();
        var fake = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(""));
        foreach (var offer in before.Concat(after))
        {
            judge.On(offer.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0m, null));
        }

        foreach (var offer in dropped)
        {
            judge.On(offer.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0m, null));
        }

        await using var services = BuildServices(db, fake, maxAttempts: 1, judge: judge, extraSettings: StopAfter(10, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(5, summary.CriteriaDropped);
        Assert.Equal(10, summary.Failed);
        Assert.Equal("answer_empty", summary.StopFailureCode);
        Assert.Equal(4, summary.NotAttempted);
        Assert.Single(fake.CallsFor(after[0].Marker));
        foreach (var offer in after.Skip(1))
        {
            Assert.Empty(fake.CallsFor(offer.Marker));
            Assert.Null(await ExtractionOfAsync(db, offer.Id));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADeferredOfferNeitherBreaksNorExtendsTheStreak()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var before = await SeedManyAsync(db, "before", 9);
        var deferred = await SeedAsync(db, "deferred");
        var after = await SeedManyAsync(db, "after", 5);
        var fake = new ScriptedChatClient()
            .On(deferred.Marker, ScriptedAnswer.Throw(new LlmRequestFailedException(502, "error status")))
            .Respond(_ => ScriptedAnswer.Reply(""));
        await using var services = BuildServices(db, fake, maxAttempts: 1, extraSettings: StopAfter(10, maxParallel: 1));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(1, summary.Deferred);
        Assert.Equal(10, summary.Failed);
        Assert.Equal("answer_empty", summary.StopFailureCode);
        Assert.Equal(4, summary.NotAttempted);
        Assert.Single(fake.CallsFor(after[0].Marker));
        Assert.All(after.Skip(1), o => Assert.Empty(fake.CallsFor(o.Marker)));
        Assert.Null(await ExtractionOfAsync(db, deferred.Id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRunSummaryLogCarriesTheStopCodeAndTheOffersNotAttemptedAndNoOfferText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offers = await SeedManyAsync(db, "logged", 5);
        var fake = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(""));
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, fake, maxAttempts: 1, logs: logs, extraSettings: StopAfter(3, maxParallel: 1));

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "StopFailureCode"));
        var state = line.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("answer_empty", state["StopFailureCode"]);
        Assert.Equal(2, state["NotAttempted"]);
        Assert.All(offers, o => Assert.DoesNotContain(o.Marker, line.Message, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunThatIsNotStoppedLogsANullStopCodeAndNoOffersNotAttempted()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "fine");
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, fake, logs: logs);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "StopFailureCode"));
        var state = line.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Null(state["StopFailureCode"]);
        Assert.Equal(0, state["NotAttempted"]);
    }
}
