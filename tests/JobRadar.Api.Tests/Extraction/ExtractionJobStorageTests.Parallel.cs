using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Extraction;

/// <summary>Several offers checked and extracted at the same time, up to Extraction:MaxParallel (#429).</summary>
public sealed partial class ExtractionJobStorageTests
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    private static Dictionary<string, string?> Parallel(int maxParallel) =>
        new() { ["Extraction:MaxParallel"] = maxParallel.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    private static CriteriaJudgment MeetsBoth() => new([Meets("c1", 0.9), Meets("c2", 0.9)], 0m, null);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithFiveSlotsAndTenDueOffersFiveCallsAreInFlightTogetherAndNeverMore()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var gate = new CallGate();
        var judge = new FakeCriteriaJudge { Gate = gate };
        var model = new ScriptedChatClient();
        for (var i = 0; i < 10; i++)
        {
            var offer = await SeedAsync(db, $"parallel-{i}", source: key);
            judge.On(offer.Marker, _ => MeetsBoth());
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString()));
        }

        await using var services = BuildServices(db, new GatedChatClient(model, gate), judge: judge, extraSettings: Parallel(5));

        var run = services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        await gate.WaitForInFlightAsync(5, GateTimeout);
        await Task.Delay(200);
        var inFlightAtFirstWait = gate.InFlight;
        await gate.ReleaseOneByOneUntilAsync(run, GateTimeout);
        var summary = await run;

        Assert.Equal(5, inFlightAtFirstWait);
        Assert.Equal(5, gate.Peak);
        Assert.Equal(20, gate.Entered);
        Assert.Equal((10, 10, 0, 0), (summary.Processed, summary.Succeeded, summary.Failed, summary.CriteriaDropped));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithOneSlotOffersAreCheckedAndExtractedOneAtATime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var gate = new CallGate();
        var judge = new FakeCriteriaJudge { Gate = gate };
        var model = new ScriptedChatClient();
        for (var i = 0; i < 4; i++)
        {
            var offer = await SeedAsync(db, $"serial-{i}", source: key);
            judge.On(offer.Marker, _ => MeetsBoth());
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString()));
        }

        await using var services = BuildServices(db, new GatedChatClient(model, gate), judge: judge, extraSettings: Parallel(1));

        var run = services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        await gate.WaitForInFlightAsync(1, GateTimeout);
        await Task.Delay(200);
        var inFlightAtFirstWait = gate.InFlight;
        await gate.ReleaseOneByOneUntilAsync(run, GateTimeout);
        var summary = await run;

        Assert.Equal(1, inFlightAtFirstWait);
        Assert.Equal(1, gate.Peak);
        Assert.Equal(8, gate.Entered);
        Assert.Equal((4, 4), (summary.Processed, summary.Succeeded));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InParallelOneOffersFailedCallAffectsOnlyThatOfferAndTheCountsAndCostsAddUp()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var deferred = await SeedAsync(db, "deferred");
        var invalid = await SeedAsync(db, "invalid");
        var tooLarge = await SeedAsync(db, "too-large");
        var d = await SeedAsync(db, "d");
        var e = await SeedAsync(db, "e");
        var f = await SeedAsync(db, "f");
        var fake = new ScriptedChatClient()
            .On(deferred.Marker, ScriptedAnswer.Throw(new LlmRequestFailedException(502, "error status")))
            .On(invalid.Marker, ScriptedAnswer.Reply("not json", 0.002))
            .On(tooLarge.Marker, ScriptedAnswer.Throw(new LlmInputTooLargeException(LlmSteps.Extraction, "Llm:Limits:Extraction:MaxInputTokens")))
            .On(d.Marker, ScriptedAnswer.Reply(Answer(d, "D").ToJsonString()))
            .On(e.Marker, ScriptedAnswer.Reply(Answer(e, "E").ToJsonString(), 0.001))
            .On(f.Marker, ScriptedAnswer.Reply(Answer(f, "F").ToJsonString(), 0.001));
        await using var services = BuildServices(db, fake, maxAttempts: 2, extraSettings: Parallel(3));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((5, 3, 2, 1), (summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred));
        Assert.Equal(0.006m, summary.TotalCostUsd);
        Assert.Equal(1, summary.CallsWithoutReportedCost);
        Assert.Equal(2, fake.CallsFor(invalid.Marker).Count);
        Assert.Single(fake.CallsFor(tooLarge.Marker));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferExtractions.AnyAsync(x => x.RawOfferId == deferred.Id));
        var invalidOutcome = await context.OfferExtractions.AsNoTracking().SingleAsync(x => x.RawOfferId == invalid.Id);
        Assert.Equal((ExtractionStatus.Failed, 2), (invalidOutcome.Status, invalidOutcome.Attempts));
        var tooLargeOutcome = await context.OfferExtractions.AsNoTracking().SingleAsync(x => x.RawOfferId == tooLarge.Id);
        Assert.Equal((ExtractionStatus.Failed, 1, LlmInputTooLargeException.ReasonCode), (tooLargeOutcome.Status, tooLargeOutcome.Attempts, tooLargeOutcome.FailureReason));
        foreach (var good in new[] { d, e, f })
        {
            Assert.Equal(ExtractionStatus.Succeeded, (await context.OfferExtractions.AsNoTracking().SingleAsync(x => x.RawOfferId == good.Id)).Status);
            Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == good.Id));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InParallelAJudgeFailureForOneOfferStoresItNotCheckedAndTheOthersAreCheckedAsUsual()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var unreachable = await SeedAsync(db, "unreachable", source: key);
        var judge = new FakeCriteriaJudge().On(unreachable.Marker, _ => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable));
        var fake = new ScriptedChatClient().On(unreachable.Marker, ScriptedAnswer.Reply(Answer(unreachable, "Unjudged").ToJsonString()));
        var others = new List<Seeded>();
        for (var i = 0; i < 4; i++)
        {
            var offer = await SeedAsync(db, $"judged-{i}", source: key);
            others.Add(offer);
            judge.On(offer.Marker, _ => MeetsBoth());
            fake.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Judged {i}").ToJsonString()));
        }

        await using var services = BuildServices(db, fake, judge: judge, extraSettings: Parallel(3));

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((5, 5, 1, 0), (summary.Processed, summary.Succeeded, summary.CriteriaNotChecked, summary.CriteriaDropped));
        Assert.Equal(CriteriaCheckOutcome.NotChecked, (await CheckOfAsync(db, unreachable.Id))?.Outcome);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == unreachable.Id));
        foreach (var offer in others)
        {
            Assert.Equal(CriteriaCheckOutcome.Checked, (await CheckOfAsync(db, offer.Id))?.Outcome);
            Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == offer.Id));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACancellationStartsNoFurtherOfferAndTheOffersSavedBeforeItStaySaved()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var model = new ScriptedChatClient();
        var seeded = new List<Seeded>();
        for (var i = 0; i < 10; i++)
        {
            var offer = await SeedAsync(db, $"cancel-{i}");
            seeded.Add(offer);
            model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString()));
        }

        using var cts = new CancellationTokenSource();
        var client = new CancelAfterSavedClient(model, () => SucceededCountAsync(db), 3, cts);
        await using var services = BuildServices(db, client, extraSettings: Parallel(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services.GetRequiredService<IExtractionJob>().RunAsync(cts.Token));

        // Three answered offers plus at most the two slots' waiting calls: nothing started after the cancellation.
        Assert.Equal(0, client.InFlight);
        Assert.True(client.Calls <= 5, $"{client.Calls} extraction calls were made.");
        await using var context = PostgresContainerFixture.NewContext(db);
        var succeeded = await context.OfferExtractions.AsNoTracking().Where(x => x.Status == ExtractionStatus.Succeeded).Select(x => x.RawOfferId).ToListAsync();
        Assert.Equal(3, succeeded.Count);
        foreach (var id in succeeded)
        {
            Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == id));
        }

        Assert.Equal(succeeded.Count, await context.OfferExtractions.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InParallelARunWithoutAConfiguredModelThrowsStartsNoFurtherOfferAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var fake = new ScriptedChatClient();
        for (var i = 0; i < 8; i++)
        {
            var offer = await SeedAsync(db, $"unconfigured-{i}");
            fake.On(offer.Marker, ScriptedAnswer.Throw(new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.Extraction), "is blank")));
        }

        await using var services = BuildServices(db, fake, extraSettings: Parallel(5));

        await Assert.ThrowsAsync<LlmNotConfiguredException>(() => services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None));

        Assert.True(fake.Calls.Count <= 5, $"{fake.Calls.Count} offers were started.");
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(0, await context.Offers.CountAsync());
        Assert.Equal(0, await context.OfferExtractions.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InParallelEachOfferHasOneSpanUnderTheRunsSpanWithOnlyItsOwnTags()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var gate = new CallGate();
        var judge = new FakeCriteriaJudge { Gate = gate };
        var model = new ScriptedChatClient();
        var expected = new Dictionary<long, (string Status, string Criteria)>();
        for (var i = 0; i < 6; i++)
        {
            var offer = await SeedAsync(db, $"span-{i}", source: key);
            if (i % 3 == 0)
            {
                judge.On(offer.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0m, null));
                expected[offer.Id] = (nameof(ExtractionStatus.Failed), nameof(CriteriaCheckOutcome.Dropped));
            }
            else
            {
                judge.On(offer.Marker, _ => MeetsBoth());
                model.On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, $"Engineer {i}").ToJsonString()));
                expected[offer.Id] = (nameof(ExtractionStatus.Succeeded), nameof(CriteriaCheckOutcome.Checked));
            }
        }

        var exporter = new CollectingExporter();
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        await using var services = BuildServices(db, model, judge: judge, extraSettings: Parallel(5));

        List<Activity> spans;
        using (var root = new Activity("extraction-parallel-span-test-run"))
        {
            root.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            root.Start();
            var run = services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            await gate.WaitForInFlightAsync(5, GateTimeout);
            await gate.ReleaseOneByOneUntilAsync(run, GateTimeout);
            await run;
            root.Stop();
            tracing.ForceFlush();
            spans = [.. exporter.Spans.Where(s => s.TraceId == root.TraceId && s.OperationName == ExtractionJob.SpanName)];
            Assert.All(spans, s => Assert.Equal(root.SpanId, s.ParentSpanId));
        }

        Assert.Equal(expected.Keys.Order(), spans.Select(s => (long)s.GetTagItem("jobradar.raw_offer.id")!).Order());
        foreach (var span in spans)
        {
            var (status, criteria) = expected[(long)span.GetTagItem("jobradar.raw_offer.id")!];
            Assert.Equal(status, span.GetTagItem("jobradar.extraction.status"));
            Assert.Equal(criteria, span.GetTagItem(ExtractionJob.CriteriaOutcomeTag));
            Assert.Equal(1, span.TagObjects.Count(t => t.Key == "jobradar.raw_offer.id"));
        }
    }

    private static async Task<int> SucceededCountAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.OfferExtractions.CountAsync(x => x.Status == ExtractionStatus.Succeeded);
    }

    /// <summary>
    /// Answers through <paramref name="inner"/> until <paramref name="saves"/> offers are saved; the first call after that
    /// cancels <paramref name="cts"/>, and every call from then on waits on its token. Counts calls and calls in flight.
    /// </summary>
    private sealed class CancelAfterSavedClient(IChatClient inner, Func<Task<int>> savedCount, int saves, CancellationTokenSource cts) : IChatClient
    {
        private int _calls;
        private int _inFlight;
        private int _cancelled;

        public int Calls => Volatile.Read(ref _calls);

        public int InFlight => Volatile.Read(ref _inFlight);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            Interlocked.Increment(ref _inFlight);
            try
            {
                if (call <= saves)
                {
                    return await inner.GetResponseAsync(messages, options, cancellationToken);
                }

                var deadline = DateTime.UtcNow + GateTimeout;
                while (!cancellationToken.IsCancellationRequested && await savedCount() < saves)
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new TimeoutException("The first offers were never saved.");
                    }

                    await Task.Delay(10, CancellationToken.None);
                }

                if (Interlocked.Exchange(ref _cancelled, 1) == 0)
                {
                    await cts.CancelAsync();
                }

                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
