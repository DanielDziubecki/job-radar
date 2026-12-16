using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Extraction;

/// <summary>The extraction job against a real Postgres database and a scripted extraction model.</summary>
public sealed class ExtractionJobStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Source = "fixture";

    // ---- AC1: valid answers are stored with every field ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ValidAnswersAreStoredAsOffersWithEveryFieldAndTheSalaryRangesInAnswerOrder()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var full = await SeedAsync(db, "full");
        var sparse = await SeedAsync(db, "sparse");
        var plain = await SeedAsync(db, "plain");
        var fake = new ScriptedChatClient()
            .On(full.Marker, ScriptedAnswer.Reply(FullAnswer(full).ToJsonString()))
            .On(sparse.Marker, ScriptedAnswer.Reply(SparseAnswer(sparse).ToJsonString()))
            .On(plain.Marker, ScriptedAnswer.Reply(Answer(plain, "Plain Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((3, 3, 0, 0, 0), (summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred, summary.Skipped));
        await using var context = PostgresContainerFixture.NewContext(db);
        var offers = await context.Offers.AsNoTracking().Include(o => o.SalaryRanges).ToListAsync();
        Assert.Equal(3, offers.Count);

        var stored = offers.Single(o => o.RawOfferId == full.Id);
        Assert.Equal("Senior .NET Engineer", stored.Title);
        Assert.Equal(full.Url, stored.Url);
        Assert.Equal("Example Corp", stored.Company);
        Assert.Equal("senior", stored.Seniority);
        Assert.Equal(["B2B", "UoP"], stored.ContractTypes);
        Assert.Equal("hybrid", stored.WorkMode);
        Assert.Equal(["Warsaw", "Remote Poland"], stored.Locations);
        Assert.Equal(["C#", ".NET", "PostgreSQL"], stored.RequiredSkills);
        Assert.Equal(["Python"], stored.NiceToHaveSkills);
        Assert.Equal(new DateOnly(2026, 12, 1), stored.PostedDate);
        Assert.Collection(
            stored.SalaryRanges.OrderBy(r => r.Position),
            r => Assert.Equal((0, "B2B", 180m, (decimal?)220m, "PLN", SalaryPeriod.Hour), (r.Position, r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal((1, "UoP", 20000m, (decimal?)26000m, "PLN", SalaryPeriod.Month), (r.Position, r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal((2, "B2B", 5000m, (decimal?)null, "EUR", SalaryPeriod.Month), (r.Position, r.ContractType, r.Min, r.Max, r.Currency, r.Period)));

        var empty = offers.Single(o => o.RawOfferId == sparse.Id);
        Assert.Equal("Engineer", empty.Title);
        Assert.Null(empty.Company);
        Assert.Null(empty.Seniority);
        Assert.Null(empty.WorkMode);
        Assert.Null(empty.PostedDate);
        Assert.Empty(empty.ContractTypes);
        Assert.Empty(empty.Locations);
        Assert.Empty(empty.RequiredSkills);
        Assert.Empty(empty.NiceToHaveSkills);
        Assert.Empty(empty.SalaryRanges);

        Assert.Equal("Plain Engineer", offers.Single(o => o.RawOfferId == plain.Id).Title);

        var outcomes = await context.OfferExtractions.AsNoTracking().ToListAsync();
        Assert.Equal(3, outcomes.Count);
        foreach (var seeded in new[] { full, sparse, plain })
        {
            var outcome = outcomes.Single(e => e.RawOfferId == seeded.Id);
            Assert.Equal((ExtractionStatus.Succeeded, seeded.ContentHash, 1, (string?)null), (outcome.Status, outcome.ContentHash, outcome.Attempts, outcome.FailureReason));
        }
    }

    // ---- AC2: what is sent to the model ---------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheCallSendsTheEmbeddedPromptAsSystemMessageThePayloadOnlyInTheUserMessageAndAJsonSchemaFormat()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "sent");
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var call = Assert.Single(fake.Calls);
        Assert.Equal(2, call.Messages.Count);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal(EmbeddedPrompt(), call.Messages[0].Text);
        Assert.Equal(ChatRole.User, call.Messages[1].Role);
        Assert.Contains(offer.Payload, call.Messages[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(offer.Marker, call.Messages[0].Text, StringComparison.Ordinal);
        Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        Assert.NotNull(((ChatResponseFormatJson)call.Options.ResponseFormat).Schema);
        Assert.False(call.Options.CarriesProfileData());
        Assert.False(call.ProfileData);
    }

    // ---- AC3: non-JSON on every attempt ---------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferAnsweredWithNonJsonOnEveryAttemptIsRecordedFailedAfterMaxAttemptsAndTheOthersAreStored()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var bad = await SeedAsync(db, "bad");
        var good = await SeedAsync(db, "good");
        var fake = new ScriptedChatClient()
            .On(bad.Marker, ScriptedAnswer.Reply("Sorry, I cannot help with that."))
            .On(good.Marker, ScriptedAnswer.Reply(Answer(good, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(2, fake.CallsFor(bad.Marker).Count);
        Assert.Equal((2, 1, 1), (summary.Processed, summary.Succeeded, summary.Failed));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == bad.Id));
        Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == good.Id));
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == bad.Id);
        Assert.Equal((ExtractionStatus.Failed, 2), (outcome.Status, outcome.Attempts));
        Assert.False(string.IsNullOrWhiteSpace(outcome.FailureReason));
    }

    // ---- AC4: one broken rule at a time ---------------------------------------------------------------

    public static TheoryData<string> RuleCases => new(ExtractionRuleCases.Names);

    [Theory]
    [MemberData(nameof(RuleCases))]
    [Trait("Category", "Integration")]
    public async Task AnAnswerBreakingOneRuleIsNotStoredAndIsRecordedFailedWhileTheOthersAreStored(string rule)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var bad = await SeedAsync(db, "rule");
        var good = await SeedAsync(db, "good");
        var broken = FullAnswer(bad);
        ExtractionRuleCases.Break(broken, rule);
        var fake = new ScriptedChatClient()
            .On(bad.Marker, ScriptedAnswer.Reply(broken.ToJsonString()))
            .On(good.Marker, ScriptedAnswer.Reply(FullAnswer(good).ToJsonString()));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((1, 1), (summary.Succeeded, summary.Failed));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == bad.Id));
        Assert.Equal(3, (await context.Offers.Include(o => o.SalaryRanges).SingleAsync(o => o.RawOfferId == good.Id)).SalaryRanges.Count);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == bad.Id);
        Assert.Equal((ExtractionStatus.Failed, 2), (outcome.Status, outcome.Attempts));
        Assert.False(string.IsNullOrWhiteSpace(outcome.FailureReason));
    }

    // ---- AC5: invalid, then valid ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnInvalidFirstAnswerFollowedByAValidOneIsStoredWithTwoAttempts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "retry");
        var fake = new ScriptedChatClient().On(
            offer.Marker,
            ScriptedAnswer.Reply("{ not json"),
            ScriptedAnswer.Reply(FullAnswer(offer).ToJsonString()));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(fake.Calls[0].Messages.Select(m => (m.Role, m.Text)), fake.Calls[1].Messages.Select(m => (m.Role, m.Text)));
        await using var context = PostgresContainerFixture.NewContext(db);
        var stored = await context.Offers.AsNoTracking().Include(o => o.SalaryRanges).SingleAsync(o => o.RawOfferId == offer.Id);
        Assert.Equal("Senior .NET Engineer", stored.Title);
        Assert.Equal(3, stored.SalaryRanges.Count);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Succeeded, 2), (outcome.Status, outcome.Attempts));
    }

    // ---- AC6: the failure is visible in logs and spans, without offer text ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedExtractionLogsAWarningAndMarksItsSpanWithoutAnyOfferOrAnswerText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "visible");
        var answer = FullAnswer(offer);
        answer["title"] = "   ";
        answer["company"] = offer.Marker;
        var exporter = new CollectingExporter();
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        var logs = new CollectingLoggerProvider();
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(answer.ToJsonString() + " " + offer.Marker));
        await using var services = BuildServices(db, fake, logs: logs);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        tracing.ForceFlush();
        var spans = exporter.Spans;

        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        var state = warning.State.ToDictionary(p => p.Key, p => Convert.ToString(p.Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(offer.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), state["RawOfferId"]);
        Assert.Equal(Source, state["Source"]);
        Assert.Equal(offer.ExternalId, state["ExternalId"]);
        Assert.False(string.IsNullOrWhiteSpace(state["FailureReason"]));

        var span = Assert.Single(spans, s => s.OperationName == ExtractionJob.SpanName && Equals(s.GetTagItem("jobradar.raw_offer.id"), offer.Id));
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.False(string.IsNullOrWhiteSpace(span.GetTagItem(ExtractionJob.FailureReasonTag)?.ToString()));

        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(offer.Marker, text, StringComparison.Ordinal)));
        foreach (var activity in spans)
        {
            var texts = new List<string> { activity.DisplayName, activity.StatusDescription ?? string.Empty };
            texts.AddRange(activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
            foreach (var activityEvent in activity.Events)
            {
                texts.Add(activityEvent.Name);
                texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
            }

            Assert.All(texts, text => Assert.DoesNotContain(offer.Marker, text, StringComparison.Ordinal));
        }
    }

    // ---- AC7: nothing is re-extracted without a content change ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondRunWithoutContentChangesCallsNoModelAndChangesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var good = await SeedAsync(db, "good");
        var bad = await SeedAsync(db, "bad");
        var fake = new ScriptedChatClient()
            .On(good.Marker, ScriptedAnswer.Reply(FullAnswer(good).ToJsonString()))
            .On(bad.Marker, ScriptedAnswer.Reply("not json"));
        await using var services = BuildServices(db, fake);
        var job = services.GetRequiredService<IExtractionJob>();
        await job.RunAsync(CancellationToken.None);
        var callsAfterFirst = fake.Calls.Count;
        var before = await SnapshotAsync(db);

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Equal(callsAfterFirst, fake.Calls.Count);
        Assert.Equal((0, 0, 0, 0, 2), (summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred, summary.Skipped));
        Assert.Equal(before, await SnapshotAsync(db));
    }

    // ---- AC8: a changed raw offer is re-extracted in place --------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AChangedRawOfferIsReExtractedReplacingItsFieldsAndRangesAndResettingTheDedupGroup()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var changed = await SeedAsync(db, "changed");
        var other = await SeedAsync(db, "other");
        var firstFake = new ScriptedChatClient()
            .On(changed.Marker, ScriptedAnswer.Reply(FullAnswer(changed).ToJsonString()))
            .On(other.Marker, ScriptedAnswer.Reply(Answer(other, "Other").ToJsonString()));
        await using (var first = BuildServices(db, firstFake))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        long offerId;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var offer = await context.Offers.SingleAsync(o => o.RawOfferId == changed.Id);
            offer.DedupGroupId = Guid.NewGuid();
            await context.SaveChangesAsync();
            offerId = offer.Id;
        }

        var updated = await ReingestAsync(db, changed, "now with a new salary");
        var newAnswer = Answer(updated, "Staff .NET Engineer");
        newAnswer["company"] = "Other Corp";
        newAnswer["salaryRanges"] = new JsonArray(new JsonObject { ["contractType"] = "B2B", ["min"] = 200, ["max"] = 240, ["currency"] = "PLN", ["period"] = "hour" });
        var fake = new ScriptedChatClient()
            .On(updated.Marker, ScriptedAnswer.Reply(newAnswer.ToJsonString()))
            .On(other.Marker, ScriptedAnswer.Reply(Answer(other, "Other").ToJsonString()));
        await using var services = BuildServices(db, fake);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var call = Assert.Single(fake.Calls);
        Assert.Contains(updated.Payload, call.Messages[1].Text, StringComparison.Ordinal);
        Assert.Equal((1, 1, 1), (summary.Processed, summary.Succeeded, summary.Skipped));
        await using var reloaded = PostgresContainerFixture.NewContext(db);
        var stored = await reloaded.Offers.AsNoTracking().Include(o => o.SalaryRanges).SingleAsync(o => o.RawOfferId == changed.Id);
        Assert.Equal(offerId, stored.Id);
        Assert.Equal("Staff .NET Engineer", stored.Title);
        Assert.Equal("Other Corp", stored.Company);
        Assert.Null(stored.DedupGroupId);
        var range = Assert.Single(await reloaded.SalaryRanges.AsNoTracking().Where(r => r.OfferId == offerId).ToListAsync());
        Assert.Equal((0, "B2B", 200m, (decimal?)240m), (range.Position, range.ContractType, range.Min, range.Max));
        var outcome = await reloaded.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == changed.Id);
        Assert.Equal((ExtractionStatus.Succeeded, updated.ContentHash), (outcome.Status, outcome.ContentHash));
    }

    // ---- AC9: a changed raw offer that fails keeps its previous record --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AChangedRawOfferThatFailsKeepsThePreviousOfferAndIsNotRetriedOnTheNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "keep");
        var firstFake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(FullAnswer(offer).ToJsonString()));
        await using (var first = BuildServices(db, firstFake))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        var beforeOffers = await OffersSnapshotAsync(db);
        var updated = await ReingestAsync(db, offer, "changed content");
        var fake = new ScriptedChatClient().On(updated.Marker, ScriptedAnswer.Reply("still not json"));
        await using var services = BuildServices(db, fake, maxAttempts: 2);
        var job = services.GetRequiredService<IExtractionJob>();

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(beforeOffers, await OffersSnapshotAsync(db));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
            Assert.Equal((ExtractionStatus.Failed, updated.ContentHash), (outcome.Status, outcome.ContentHash));
        }

        var calls = fake.Calls.Count;
        var second = await job.RunAsync(CancellationToken.None);

        Assert.Equal(calls, fake.Calls.Count);
        Assert.Equal((0, 1), (second.Processed, second.Skipped));
    }

    // ---- AC11, AC12, AC13: cost --------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheSummaryReportsTotalCostAndCostPerThousandOffersAndEachOutcomeItsOwnCost()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedAsync(db, "a");
        var b = await SeedAsync(db, "b");
        var c = await SeedAsync(db, "c");
        var retried = await SeedAsync(db, "retried");
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(a, "A").ToJsonString(), 0.001))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(b, "B").ToJsonString(), 0.001))
            .On(c.Marker, ScriptedAnswer.Reply(Answer(c, "C").ToJsonString(), 0.001))
            .On(retried.Marker, ScriptedAnswer.Reply("nope", 0.001), ScriptedAnswer.Reply(Answer(retried, "R").ToJsonString(), 0.001));
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, fake, maxAttempts: 2, logs: logs);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((4, 4, 0), (summary.Processed, summary.Succeeded, summary.CallsWithoutReportedCost));
        Assert.Equal(0.005m, summary.TotalCostUsd);
        Assert.Equal(1.25m, summary.CostPerThousandOffersUsd);
        await using var context = PostgresContainerFixture.NewContext(db);
        var costs = await context.OfferExtractions.AsNoTracking().ToDictionaryAsync(e => e.RawOfferId, e => e.CostUsd);
        Assert.Equal(0.002m, costs[retried.Id]);
        Assert.Equal(0.001m, costs[a.Id]);
        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "CostPerThousandOffersUsd"));
        var state = info.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(4, state["Processed"]);
        Assert.Equal(0.005m, state["TotalCostUsd"]);
        Assert.Equal(1.25m, state["CostPerThousandOffersUsd"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADeferredOfferCountsItsCostButIsNotProcessedAndUncostedCallsAreCounted()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedAsync(db, "a");
        var b = await SeedAsync(db, "b");
        var c = await SeedAsync(db, "c");
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply("not json", 0.002), ScriptedAnswer.Throw(new LlmRequestFailedException(502, "error status")))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(b, "B").ToJsonString()))
            .On(c.Marker, ScriptedAnswer.Reply(Answer(c, "C").ToJsonString(), 0.001));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((2, 2, 0, 1, 1), (summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred, summary.CallsWithoutReportedCost));
        Assert.Equal(0.003m, summary.TotalCostUsd);
        Assert.Equal(1.5m, summary.CostPerThousandOffersUsd);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == a.Id));
        Assert.False(await context.OfferExtractions.AnyAsync(e => e.RawOfferId == a.Id));
        Assert.Null((await context.OfferExtractions.SingleAsync(e => e.RawOfferId == b.Id)).CostUsd);
        Assert.Equal(0.001m, (await context.OfferExtractions.SingleAsync(e => e.RawOfferId == c.Id)).CostUsd);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWithNothingDueCallsNoModelAndReportsZeroCostAndNoCostPerThousand()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var fake = new ScriptedChatClient();
        await using var services = BuildServices(db, fake);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Equal(new ExtractionRunSummary(0, 0, 0, 0, 0, 0m, 0, null), summary);
    }

    // ---- AC14: a deferred offer is tried again --------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferDeferredByARequestFailureIsExtractedOnTheNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var flaky = await SeedAsync(db, "flaky");
        var good = await SeedAsync(db, "good");
        var firstFake = new ScriptedChatClient()
            .On(flaky.Marker, ScriptedAnswer.Throw(new LlmRequestFailedException(null, "HttpRequestException")))
            .On(good.Marker, ScriptedAnswer.Reply(Answer(good, "Good").ToJsonString()));
        await using (var first = BuildServices(db, firstFake))
        {
            var summary = await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            Assert.Equal((1, 1), (summary.Succeeded, summary.Deferred));
        }

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == flaky.Id));
            Assert.False(await context.OfferExtractions.AnyAsync(e => e.RawOfferId == flaky.Id));
            Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == good.Id));
        }

        var fake = new ScriptedChatClient().On(flaky.Marker, ScriptedAnswer.Reply(Answer(flaky, "Flaky").ToJsonString()));
        await using var services = BuildServices(db, fake);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        await using var reloaded = PostgresContainerFixture.NewContext(db);
        Assert.Equal("Flaky", (await reloaded.Offers.SingleAsync(o => o.RawOfferId == flaky.Id)).Title);
        var outcome = await reloaded.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == flaky.Id);
        Assert.Equal((ExtractionStatus.Succeeded, 1), (outcome.Status, outcome.Attempts));
    }

    // ---- AC15: no model configured --------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWithoutAConfiguredModelThrowsAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedAsync(db, "a");
        var b = await SeedAsync(db, "b");
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Throw(new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.Extraction), "is blank")))
            .On(b.Marker, ScriptedAnswer.Throw(new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.Extraction), "is blank")));
        await using var services = BuildServices(db, fake);

        await Assert.ThrowsAsync<LlmNotConfiguredException>(() => services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None));

        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(0, await context.Offers.CountAsync());
        Assert.Equal(0, await context.OfferExtractions.CountAsync());
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    /// <summary>Keeps every finished span of this test's own tracer provider.</summary>
    private sealed class CollectingExporter : BaseExporter<Activity>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Activity> _spans = new();

        public IReadOnlyList<Activity> Spans => _spans.ToArray();

        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
            {
                _spans.Enqueue(activity);
            }

            return ExportResult.Success;
        }
    }

    private sealed record Seeded(long Id, string ExternalId, string Marker, string Url, string Payload, string ContentHash);

    private static ServiceProvider BuildServices(string connectionString, IChatClient extraction, int? maxAttempts = null, CollectingLoggerProvider? logs = null)
    {
        var settings = new Dictionary<string, string?>();
        if (maxAttempts is { } attempts)
        {
            settings["Extraction:MaxAttempts"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<IRawOfferStore, RawOfferStore>();
        services.AddSingleton(TimeProvider.System);
        services.AddKeyedSingleton(LlmSteps.Extraction, extraction);
        services.AddJobRadarExtraction(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Saves a synthetic raw offer through <see cref="IRawOfferStore"/>; its payload carries a unique marker and its URL.</summary>
    private static async Task<Seeded> SeedAsync(string connectionString, string label, string extra = "")
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var marker = $"marker-{Guid.NewGuid():N}";
        var url = $"https://example.test/offers/{externalId}";
        var payload = $$"""{ "externalId": "{{externalId}}", "url": "{{url}}", "content": "Made-up offer for tests {{marker}}. {{extra}}" }""";
        return await SaveAsync(connectionString, externalId, marker, url, payload);
    }

    /// <summary>Saves new content under the same raw offer, as ingestion does when an offer changes.</summary>
    private static async Task<Seeded> ReingestAsync(string connectionString, Seeded offer, string change)
    {
        var marker = $"marker-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{offer.ExternalId}}", "url": "{{offer.Url}}", "content": "Made-up offer for tests {{marker}}, {{change}}." }""";
        var saved = await SaveAsync(connectionString, offer.ExternalId, marker, offer.Url, payload);
        Assert.Equal(offer.Id, saved.Id);
        return saved;
    }

    private static async Task<Seeded> SaveAsync(string connectionString, string externalId, string marker, string url, string payload)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(Source, externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        return new Seeded(raw.Id, externalId, marker, url, payload, hash);
    }

    private static JsonObject Answer(Seeded offer, string title) => new()
    {
        ["title"] = title,
        ["company"] = null,
        ["seniority"] = null,
        ["contractTypes"] = new JsonArray(),
        ["salaryRanges"] = new JsonArray(),
        ["workMode"] = null,
        ["locations"] = new JsonArray(),
        ["requiredSkills"] = new JsonArray(),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = offer.Url,
    };

    private static JsonObject SparseAnswer(Seeded offer) => Answer(offer, "Engineer");

    private static JsonObject FullAnswer(Seeded offer) => new()
    {
        ["title"] = "Senior .NET Engineer",
        ["company"] = "Example Corp",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B", "UoP"),
        ["salaryRanges"] = new JsonArray(
            new JsonObject { ["contractType"] = "B2B", ["min"] = 180, ["max"] = 220, ["currency"] = "PLN", ["period"] = "hour" },
            new JsonObject { ["contractType"] = "UoP", ["min"] = 20000, ["max"] = 26000, ["currency"] = "PLN", ["period"] = "month" },
            new JsonObject { ["contractType"] = "B2B", ["min"] = 5000, ["max"] = null, ["currency"] = "EUR", ["period"] = "month" }),
        ["workMode"] = "hybrid",
        ["locations"] = new JsonArray("Warsaw", "Remote Poland"),
        ["requiredSkills"] = new JsonArray("C#", ".NET", "PostgreSQL"),
        ["niceToHaveSkills"] = new JsonArray("Python"),
        ["postedDate"] = "2026-12-01",
        ["url"] = offer.Url,
    };

    private static string EmbeddedPrompt()
    {
        using var stream = typeof(ExtractionJob).Assembly.GetManifestResourceStream("JobRadar.Core.Extraction.Prompts.extraction.md");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<List<string>> SnapshotAsync(string connectionString)
    {
        var rows = await OffersSnapshotAsync(connectionString);
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        rows.AddRange((await context.OfferExtractions.AsNoTracking().OrderBy(e => e.RawOfferId).ToListAsync())
            .Select(e => $"extraction {e.RawOfferId} {e.ContentHash} {e.Status} {e.Attempts} {e.FailureReason} {e.CostUsd} {e.ExtractedAt:O}"));
        return rows;
    }

    private static async Task<List<string>> OffersSnapshotAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var offers = await context.Offers.AsNoTracking().OrderBy(o => o.Id).ToListAsync();
        var ranges = await context.SalaryRanges.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        return offers
            .Select(o => $"offer {o.Id} {o.RawOfferId} {o.Title} {o.Url} {o.Company} {o.Seniority} {string.Join('|', o.ContractTypes)} {o.WorkMode} {string.Join('|', o.Locations)} {string.Join('|', o.RequiredSkills)} {string.Join('|', o.NiceToHaveSkills)} {o.PostedDate} {o.DedupGroupId}")
            .Concat(ranges.Select(r => $"range {r.Id} {r.OfferId} {r.Position} {r.ContractType} {r.Min} {r.Max} {r.Currency} {r.Period}"))
            .ToList();
    }
}
