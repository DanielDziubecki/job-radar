using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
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
public sealed partial class ExtractionJobStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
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

        AssertStoredAsFullAnswer(offers.Single(o => o.RawOfferId == full.Id), full);
        AssertStoredAsEmptyAnswer(offers.Single(o => o.RawOfferId == sparse.Id), sparse, "Engineer");
        AssertStoredAsEmptyAnswer(offers.Single(o => o.RawOfferId == plain.Id), plain, "Plain Engineer");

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

    // One field rule and one cross-field rule; ExtractionValidatorTests runs every rule of ExtractionRuleCases.Names in memory.
    public static TheoryData<string> RuleCases => new("blank title", "max below min");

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
            .On(bad.Marker, ScriptedAnswer.Reply(ExtractionRuleCases.ToAnswerJson(broken)))
            .On(good.Marker, ScriptedAnswer.Reply(FullAnswer(good).ToJsonString()));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((1, 1), (summary.Succeeded, summary.Failed));
        Assert.Equal(2, fake.CallsFor(bad.Marker).Count);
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
        AssertStoredAsFullAnswer(await context.Offers.AsNoTracking().Include(o => o.SalaryRanges).SingleAsync(o => o.RawOfferId == offer.Id), offer);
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
        IReadOnlyList<Activity> spans;
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        var logs = new CollectingLoggerProvider();
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(answer.ToJsonString() + " " + offer.Marker));
        await using var services = BuildServices(db, fake, logs: logs);

        // The tracer provider listens process-wide, and other test classes run extraction in parallel on their own
        // databases, where raw offer ids also start at 1. A recorded parent activity gives this run its own trace,
        // so only its spans are checked.
        using (var run = new Activity("extraction-test-run"))
        {
            run.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            run.Start();
            await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            run.Stop();
            tracing.ForceFlush();
            var traceId = run.TraceId;
            spans = [.. exporter.Spans.Where(s => s.TraceId == traceId)];
        }

        // The prompt provider also warns (keys_missing) when no Langfuse keys are configured; this test is strict
        // about the extraction job's own warning, and the leak check below still covers every captured entry.
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(ExtractionJob).FullName);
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

    // ---- #421: an answer cut off by the output limit is answer_truncated -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEmptyAnswerCutOffByLengthIsRecordedFailedAsTruncatedAndItsWarningCarriesTheFinishReasonAndReasoningTokens()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "truncated");
        var exporter = new CollectingExporter();
        IReadOnlyList<Activity> spans;
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        var logs = new CollectingLoggerProvider();
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Finished(string.Empty, ChatFinishReason.Length, 2048));
        await using var services = BuildServices(db, fake, maxAttempts: 2, logs: logs);

        // A recorded parent activity gives this run its own trace (see the test above).
        using (var run = new Activity("extraction-truncated-run"))
        {
            run.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            run.Start();
            await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            run.Stop();
            tracing.ForceFlush();
            var traceId = run.TraceId;
            spans = [.. exporter.Spans.Where(s => s.TraceId == traceId)];
        }

        Assert.Equal(2, fake.CallsFor(offer.Marker).Count);
        await using var context = PostgresContainerFixture.NewContext(db);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Failed, 2, "answer_truncated"), (outcome.Status, outcome.Attempts, outcome.FailureReason));

        var span = Assert.Single(spans, s => s.OperationName == ExtractionJob.SpanName && Equals(s.GetTagItem("jobradar.raw_offer.id"), offer.Id));
        Assert.Equal("answer_truncated", span.GetTagItem(ExtractionJob.FailureReasonTag));

        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(ExtractionJob).FullName);
        var state = warning.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("answer_truncated", state["FailureReason"]);
        Assert.Equal("length", state["FinishReason"]);
        Assert.Equal(2048L, state["ReasoningTokens"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANonJsonAnswerCutOffByLengthIsTruncatedAndEachRejectedAttemptLogsTheFinishReasonAndReasoningTokens()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "cut");
        var logs = new CollectingLoggerProvider();
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Finished("{\"title\": \"Sen", ChatFinishReason.Length, 1900));
        await using var services = BuildServices(db, fake, maxAttempts: 2, logs: logs);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Failed, "answer_truncated"), (outcome.Status, outcome.FailureReason));
        var rejected = logs.Entries.Where(e => e.Level == LogLevel.Debug && e.Category == typeof(ExtractionJob).FullName && e.Message.Contains("rejected", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, rejected.Count);
        Assert.All(rejected, entry =>
        {
            var state = entry.State.ToDictionary(p => p.Key, p => p.Value);
            Assert.Equal("answer_truncated", state["FailureReason"]);
            Assert.Equal("length", state["FinishReason"]);
            Assert.Equal(1900L, state["ReasoningTokens"]);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEmptyAnswerThatStoppedIsStillAnswerEmptyAndItsWarningCarriesFinishReasonStop()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "stopped");
        var logs = new CollectingLoggerProvider();
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Finished(string.Empty, ChatFinishReason.Stop));
        await using var services = BuildServices(db, fake, maxAttempts: 1, logs: logs);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Failed, "answer_empty"), (outcome.Status, outcome.FailureReason));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(ExtractionJob).FullName);
        var state = warning.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("answer_empty", state["FailureReason"]);
        Assert.Equal("stop", state["FinishReason"]);
        Assert.Null(state["ReasoningTokens"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ATruncatedFirstAnswerFollowedByAValidOneIsStoredSucceededWithTwoAttempts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "recovered");
        var fake = new ScriptedChatClient().On(
            offer.Marker,
            ScriptedAnswer.Finished(string.Empty, ChatFinishReason.Length, 2048),
            ScriptedAnswer.Reply(FullAnswer(offer).ToJsonString()));
        await using var services = BuildServices(db, fake, maxAttempts: 2);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Succeeded, 2, (string?)null), (outcome.Status, outcome.Attempts, outcome.FailureReason));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ATruncatedAnswerHoldingTheOfferMarkerNeverReachesLogsOrSpans()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "truncmark");
        var exporter = new CollectingExporter();
        IReadOnlyList<Activity> spans;
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        var logs = new CollectingLoggerProvider();
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Finished("{\"company\": \"" + offer.Marker, ChatFinishReason.Length, 2048));
        await using var services = BuildServices(db, fake, maxAttempts: 2, logs: logs);

        using (var run = new Activity("extraction-truncated-marker-run"))
        {
            run.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            run.Start();
            await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            run.Stop();
            tracing.ForceFlush();
            var traceId = run.TraceId;
            spans = [.. exporter.Spans.Where(s => s.TraceId == traceId)];
        }

        // Prove the path ran before checking that nothing leaked.
        Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(ExtractionJob).FullName);
        var span = Assert.Single(spans, s => s.OperationName == ExtractionJob.SpanName && Equals(s.GetTagItem("jobradar.raw_offer.id"), offer.Id));
        Assert.Equal("answer_truncated", span.GetTagItem(ExtractionJob.FailureReasonTag));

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

        var newUrl = $"https://example.test/offers/{changed.ExternalId}/v2";
        var updated = await ReingestAsync(db, changed, "now with a new salary", newUrl);
        var newAnswer = new JsonObject
        {
            ["title"] = "Staff .NET Engineer",
            ["company"] = "Other Corp",
            ["seniority"] = "lead",
            ["contractTypes"] = new JsonArray("UoP"),
            ["salaryRanges"] = new JsonArray(new JsonObject { ["contractType"] = "UoP", ["min"] = 300000, ["max"] = 360000, ["currency"] = "USD", ["period"] = "year" }),
            ["workMode"] = "remote",
            ["locations"] = new JsonArray(),
            ["requiredSkills"] = new JsonArray("Go"),
            ["niceToHaveSkills"] = new JsonArray(),
            ["postedDate"] = null,
            ["url"] = newUrl,
        };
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
        Assert.Equal((offerId, changed.Id), (stored.Id, stored.RawOfferId));
        Assert.Equal("Staff .NET Engineer", stored.Title);
        Assert.Equal(newUrl, stored.Url);
        Assert.Equal("Other Corp", stored.Company);
        Assert.Equal("lead", stored.Seniority);
        Assert.Equal(["UoP"], stored.ContractTypes);
        Assert.Equal("remote", stored.WorkMode);
        Assert.Empty(stored.Locations);
        Assert.Equal(["Go"], stored.RequiredSkills);
        Assert.Empty(stored.NiceToHaveSkills);
        Assert.Null(stored.PostedDate);
        Assert.Null(stored.DedupGroupId);
        var range = Assert.Single(await reloaded.SalaryRanges.AsNoTracking().Where(r => r.OfferId == offerId).ToListAsync());
        Assert.Equal((0, "UoP", 300000m, (decimal?)360000m, "USD", SalaryPeriod.Year), (range.Position, range.ContractType, range.Min, range.Max, range.Currency, range.Period));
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

    // ---- #432 AC8: a "kontrakt B2B" answer is stored as B2B and found by the contract rule and filters -----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferExtractedAsKontraktB2BIsStoredAsB2BAndMatchedByTheContractDealBreakerAndTheMarketFilters()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var seeded = await SeedAsync(db, "b2b-long");
        var answer = Answer(seeded, "Tidewright Engineer");
        answer["contractTypes"] = new JsonArray("kontrakt B2B");
        answer["salaryRanges"] = new JsonArray(
            new JsonObject { ["contractType"] = "kontrakt B2B", ["min"] = 180, ["max"] = 220, ["currency"] = "PLN", ["period"] = "hour" });
        var fake = new ScriptedChatClient().On(seeded.Marker, ScriptedAnswer.Reply(answer.ToJsonString()));
        await using var services = BuildServices(db, fake);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        var stored = await context.Offers.AsNoTracking().Include(o => o.SalaryRanges).SingleAsync(o => o.RawOfferId == seeded.Id);
        Assert.Equal(["B2B"], stored.ContractTypes);
        Assert.Equal("B2B", Assert.Single(stored.SalaryRanges).ContractType);

        var profile = JobRadar.Core.Profile.ProfileParser.Parse("## CV summary\nRestores tide clocks.\n## Must-haves\n## Deal-breakers\n- contract-type: B2B\n## Preferences\n");
        var filtered = HardFilter.Evaluate(stored, profile.DealBreakers);
        Assert.False(filtered.Passed);
        Assert.Equal([new HardFilterRejection(JobRadar.Core.Profile.DealBreakerKind.ContractType, 0)], filtered.Rejections);

        var b2b = new JobRadar.Core.Market.OfferSearchFilters(contractTypes: ["B2B"]);
        Assert.Equal(1, (await new JobRadar.Core.Market.MarketAggregates(context).CountOffersAsync(b2b, CancellationToken.None)).Count);
        var retriever = new JobRadar.Core.Market.HybridRetriever(
            context,
            new ScriptedEmbeddingGenerator(),
            new LlmOptions { Embeddings = new LlmModelOptions { Model = "fake/embed" } });
        var found = await retriever.RetrieveAsync("Tidewright", b2b, 20, CancellationToken.None);
        Assert.Equal([stored.Id], found.Select(r => r.OfferId));
    }

    // ---- #432 AC9: offers stored earlier keep their contract names -------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferStoredEarlierWithLongContractNamesIsNotChangedByTheNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var seeded = await SeedAsync(db, "stored-long");
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var offer = new Offer("Earlier Engineer", seeded.Url, seeded.Id);
            offer.ReplaceExtractedFields(
                "Earlier Engineer", seeded.Url, null, null, ["kontrakt B2B"],
                [new SalaryRange("kontrakt B2B", 180m, 220m, "PLN", SalaryPeriod.Hour)], null, [], [], [], null);
            context.Offers.Add(offer);
            context.OfferExtractions.Add(new OfferExtraction(seeded.Id, seeded.ContentHash, ExtractionStatus.Succeeded, 1, null, null, DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        var fake = new ScriptedChatClient();
        await using var services = BuildServices(db, fake);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(fake.Calls);
        await using var reloaded = PostgresContainerFixture.NewContext(db);
        var stored = await reloaded.Offers.AsNoTracking().Include(o => o.SalaryRanges).SingleAsync(o => o.RawOfferId == seeded.Id);
        Assert.Equal(["kontrakt B2B"], stored.ContractTypes);
        Assert.Equal("kontrakt B2B", Assert.Single(stored.SalaryRanges).ContractType);
    }

    // ---- M1-T11 AC4: an over-limit extraction request is stored as Failed/input_too_large -----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseExtractionRequestIsTooLargeIsStoredFailedAfterOneCallAndSkippedWhileUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var big = await SeedAsync(db, "big");
        var good = await SeedAsync(db, "good");
        var fake = new ScriptedChatClient()
            .On(big.Marker, ScriptedAnswer.Throw(new LlmInputTooLargeException(LlmSteps.Extraction, LlmLimits.MaxInputTokensSetting(LlmSteps.Extraction))))
            .On(good.Marker, ScriptedAnswer.Reply(Answer(good, "Good").ToJsonString()));
        await using var services = BuildServices(db, fake, maxAttempts: 3);
        var job = services.GetRequiredService<IExtractionJob>();

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Single(fake.CallsFor(big.Marker));
        Assert.Equal((2, 1, 1, 0), (summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == big.Id));
            var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == big.Id);
            Assert.Equal((ExtractionStatus.Failed, 1, "input_too_large", big.ContentHash), (outcome.Status, outcome.Attempts, outcome.FailureReason, outcome.ContentHash));
            Assert.Null(outcome.CostUsd);
            Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == good.Id));
        }

        var calls = fake.Calls.Count;
        var second = await job.RunAsync(CancellationToken.None);

        Assert.Equal(calls, fake.Calls.Count);
        Assert.Equal((0, 2), (second.Processed, second.Skipped));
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
        Assert.Equal(
            new Dictionary<long, decimal?> { [a.Id] = 0.001m, [b.Id] = 0.001m, [c.Id] = 0.001m, [retried.Id] = 0.002m },
            costs);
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
        Assert.Equal(new ExtractionRunSummary(0, 0, 0, 0, 0, 0m, 0, null, 0, 0, 0m), summary);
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

    // ---- M1-T7 AC1, AC4: the prompt comes from Langfuse, with the embedded copy as fallback ------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfusePromptIsSentAsTheSystemMessageAndTaggedByNameVersionAndSourceOnTheOfferSpan()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "langfuse");
        var keys = SyntheticLangfuseKeys.Create("extraction-prompt");
        var langfuse = new RecordingHttpHandler { Respond = _ => FakeLangfuse.TextPrompt("extraction", 7, "LF extraction text") };
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        var exporter = new CollectingExporter();
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        await using var services = BuildServices(db, fake, langfuse: langfuse, extraSettings: LangfuseSettings(keys));

        using (var run = new Activity("extraction-prompt-test-run"))
        {
            run.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            run.Start();
            var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            run.Stop();
            tracing.ForceFlush();
            Assert.Equal(1, summary.Succeeded);
            var spans = exporter.Spans.Where(s => s.TraceId == run.TraceId).ToList();
            var span = Assert.Single(spans, s => s.OperationName == ExtractionJob.SpanName);
            Assert.Equal("extraction", span.GetTagItem(PromptResolution.NameTag));
            Assert.Equal(7, span.GetTagItem(PromptResolution.VersionTag));
            Assert.Equal("langfuse", span.GetTagItem(PromptResolution.SourceTag));
            Assert.All(spans, s => Assert.All(s.TagObjects, t =>
                Assert.DoesNotContain("LF extraction text", Convert.ToString(t.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal)));
        }

        var call = Assert.Single(fake.Calls);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal("LF extraction text", call.Messages[0].Text);
        Assert.Equal(keys.Authorization, Assert.Single(langfuse.Requests).Authorization);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseFailureSendsTheEmbeddedPromptTagsTheSpanEmbeddedAndLogsNoResponseBody()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "langfuse-down");
        var keys = SyntheticLangfuseKeys.Create("extraction-prompt-down");
        var sentinel = $"body-sentinel-{Guid.NewGuid():N}";
        var langfuse = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(System.Net.HttpStatusCode.InternalServerError, $"{{\"error\":\"{sentinel}\"}}"),
        };
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        var logs = new CollectingLoggerProvider();
        var exporter = new CollectingExporter();
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        await using var services = BuildServices(db, fake, logs: logs, langfuse: langfuse, extraSettings: LangfuseSettings(keys));

        using (var run = new Activity("extraction-fallback-test-run"))
        {
            run.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            run.Start();
            var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            run.Stop();
            tracing.ForceFlush();
            Assert.Equal(1, summary.Succeeded);
            var span = Assert.Single(exporter.Spans, s => s.TraceId == run.TraceId && s.OperationName == ExtractionJob.SpanName);
            Assert.Equal("extraction", span.GetTagItem(PromptResolution.NameTag));
            Assert.Equal("embedded", span.GetTagItem(PromptResolution.VersionTag));
            Assert.Equal("embedded", span.GetTagItem(PromptResolution.SourceTag));
        }

        Assert.Equal(ExtractionJob.SystemPrompt, Assert.Single(fake.Calls).Messages[0].Text);
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal)));
    }

    // ---- M1-T6: offers from a source with criteria are judged before extraction ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseB2BCriterionFailsAtHighProbabilityIsDroppedWithoutAnExtractionCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var offer = await SeedAsync(db, "dropped", source: key);
        var judge = new FakeCriteriaJudge().On(offer.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0.0004m, null));
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Single(judge.Calls);
        Assert.Empty(fake.Calls);
        Assert.Equal((1, 0, 0, 1), (summary.Processed, summary.Succeeded, summary.Failed, summary.CriteriaDropped));
        var check = await CheckOfAsync(db, offer.Id);
        Assert.NotNull(check);
        Assert.Equal((CriteriaCheckOutcome.Dropped, offer.ContentHash), (check.Outcome, check.ContentHash));
        await using var context = PostgresContainerFixture.NewContext(db);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Failed, "criteria_failed", 0), (outcome.Status, outcome.FailureReason, outcome.Attempts));
        Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == offer.Id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseB2BCriterionFailsAtLowProbabilityIsCheckedAndExtracted()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var offer = await SeedAsync(db, "kept", source: key);
        var judge = new FakeCriteriaJudge().On(offer.Marker, _ => new CriteriaJudgment([Fails("c1", 0.6), Unclear("c2", 0.7)], 0m, null));
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var (_, judged) = Assert.Single(judge.Calls);
        Assert.Equal(["c1", "c2", "c3"], judged.Criteria.Select(c => c.Id));
        Assert.Single(fake.Calls);
        Assert.Equal((1, 1, 0), (summary.Processed, summary.Succeeded, summary.CriteriaDropped));
        var check = await CheckOfAsync(db, offer.Id);
        Assert.NotNull(check);
        Assert.Equal(CriteriaCheckOutcome.Checked, check.Outcome);
        var verdicts = JsonNode.Parse(check.Verdicts!)!.AsArray();
        Assert.Equal(
            ["c1:fails:0.6", "c2:unclear:0.7"],
            verdicts.Select(v => $"{v!["criterion"]}:{v["verdict"]}:{v["probability"]!.GetValue<double>().ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        Assert.All(verdicts, v => Assert.Equal(["criterion", "probability", "verdict"], v!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal)));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(ExtractionStatus.Succeeded, (await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id)).Status);
        Assert.True(await context.Offers.AnyAsync(o => o.RawOfferId == offer.Id));
    }

    public static TheoryData<string> JudgeFailures => new() { "request_failed", "not_configured", "unknown_shape" };

    [Theory]
    [MemberData(nameof(JudgeFailures))]
    [Trait("Category", "Integration")]
    public async Task AJudgeFailureStoresNotCheckedWithAReasonAndTheOfferIsExtracted(string kind)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var offer = await SeedAsync(db, "unjudged", source: key);
        var judge = new FakeCriteriaJudge().On(offer.Marker, _ => kind switch
        {
            "request_failed" => throw new LlmRequestFailedException(503, "error status"),
            "not_configured" => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.NotConfigured, Setting: "Llm:Steps:CriteriaJudge:Model"),
            _ => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.UnknownAnswerShape),
        });
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal((1, 1, 0), (summary.Succeeded, summary.CriteriaNotChecked, summary.CriteriaDropped));
        Assert.Single(fake.Calls);
        var check = await CheckOfAsync(db, offer.Id);
        Assert.NotNull(check);
        Assert.Equal(CriteriaCheckOutcome.NotChecked, check.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(check.ReasonCode));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(ExtractionStatus.Succeeded, (await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id)).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UnchangedJudgedOffersAreNotJudgedOrExtractedAgainOnTheNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var dropped = await SeedAsync(db, "dropped", source: key);
        var checkedOffer = await SeedAsync(db, "checked", source: key);
        var notChecked = await SeedAsync(db, "not-checked", source: key);
        var judge = new FakeCriteriaJudge()
            .On(dropped.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0m, null))
            .On(checkedOffer.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0m, null))
            .On(notChecked.Marker, _ => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable));
        var fake = new ScriptedChatClient()
            .On(checkedOffer.Marker, ScriptedAnswer.Reply(Answer(checkedOffer, "Checked").ToJsonString()))
            .On(notChecked.Marker, ScriptedAnswer.Reply(Answer(notChecked, "Not checked").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);
        var job = services.GetRequiredService<IExtractionJob>();
        await job.RunAsync(CancellationToken.None);
        var (judgeCalls, modelCalls) = (judge.Calls.Count, fake.Calls.Count);
        var before = await SnapshotAsync(db);
        Assert.Contains(before, row => row.StartsWith($"check {dropped.Id} ", StringComparison.Ordinal));

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Equal((judgeCalls, modelCalls), (judge.Calls.Count, fake.Calls.Count));
        Assert.Equal((0, 3), (summary.Processed, summary.Skipped));
        Assert.Equal(before, await SnapshotAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADroppedOfferWithNewContentIsJudgedAgainAndItsCheckReplaced()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var offer = await SeedAsync(db, "rejudged", source: key);
        var firstJudge = new FakeCriteriaJudge().On(offer.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0m, null));
        await using (var first = BuildServices(db, new ScriptedChatClient(), judge: firstJudge))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        var updated = await ReingestAsync(db, offer, "now on B2B");
        var judge = new FakeCriteriaJudge().On(updated.Marker, _ => new CriteriaJudgment([Meets("c1", 0.95), Meets("c2", 0.9)], 0m, null));
        var fake = new ScriptedChatClient().On(updated.Marker, ScriptedAnswer.Reply(Answer(updated, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Contains(updated.Marker, Assert.Single(judge.Calls).OfferText, StringComparison.Ordinal);
        var check = await CheckOfAsync(db, offer.Id);
        Assert.NotNull(check);
        Assert.Equal((CriteriaCheckOutcome.Checked, updated.ContentHash), (check.Outcome, check.ContentHash));
        Assert.Single(fake.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AfterAFilterEditOnlyOffersFetchedUnderTheSourcesNewKeyAreJudgedWithTheNewCriteria()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var oldKey = await SeedSourceAsync(db, B2BCriteria());
        var earlier = await SeedAsync(db, "earlier", source: oldKey);
        var firstJudge = new FakeCriteriaJudge().On(earlier.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0m, null));
        var firstModel = new ScriptedChatClient().On(earlier.Marker, ScriptedAnswer.Reply(Answer(earlier, "Earlier").ToJsonString()));
        await using (var first = BuildServices(db, firstModel, judge: firstJudge))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        var earlierCheck = await CheckOfAsync(db, earlier.Id);
        Assert.NotNull(earlierCheck);
        var edited = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, "Python backend")]);
        string newKey;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var source = Assert.Single(await store.ListAsync(CancellationToken.None));
            Assert.True(await store.EditAsync(
                source.Id, source.DisplayName, source.Kind, source.Url, "Python backend", edited.ToJson(), source.ReadPlan, source.Enabled, CancellationToken.None));
            newKey = Assert.Single(await store.ListAsync(CancellationToken.None)).ArchiveKey;
        }

        Assert.NotEqual(oldKey, newKey);
        var later = await SeedAsync(db, "later", source: newKey);
        var judge = new FakeCriteriaJudge().On(later.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9)], 0m, null));
        var model = new ScriptedChatClient().On(later.Marker, ScriptedAnswer.Reply(Answer(later, "Later").ToJsonString()));
        await using var services = BuildServices(db, model, judge: judge);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var call = Assert.Single(judge.Calls);
        Assert.Contains(later.Marker, call.OfferText, StringComparison.Ordinal);
        Assert.Equal(edited, call.Criteria);
        Assert.NotNull(await CheckOfAsync(db, later.Id));
        var earlierAfter = await CheckOfAsync(db, earlier.Id);
        Assert.NotNull(earlierAfter);
        Assert.Equal((earlierCheck.Outcome, earlierCheck.ContentHash, earlierCheck.CheckedAt), (earlierAfter.Outcome, earlierAfter.ContentHash, earlierAfter.CheckedAt));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersFromConfiguredSourcesSourcesWithoutCriteriaAndSalaryOnlySourcesAreNotJudged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var noCriteria = await SeedSourceAsync(db, null);
        var salaryOnly = await SeedSourceAsync(db, new SourceCriteria(
            [new SourceCriterion("c1", SourceCriterionKind.SalaryFloor, "At least 150 PLN per hour", new SalaryFloor(150m, "PLN", SalaryPeriod.Hour))]));
        var configured = await SeedAsync(db, "configured");
        var plain = await SeedAsync(db, "plain", source: noCriteria);
        var salary = await SeedAsync(db, "salary", source: salaryOnly);
        var judge = new FakeCriteriaJudge();
        var fake = new ScriptedChatClient()
            .On(configured.Marker, ScriptedAnswer.Reply(Answer(configured, "A").ToJsonString()))
            .On(plain.Marker, ScriptedAnswer.Reply(Answer(plain, "B").ToJsonString()))
            .On(salary.Marker, ScriptedAnswer.Reply(Answer(salary, "C").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(judge.Calls);
        Assert.Equal((3, 3, 0, 0), (summary.Processed, summary.Succeeded, summary.CriteriaDropped, summary.CriteriaNotChecked));
        Assert.Equal(3, fake.Calls.Count);
        Assert.All(fake.Calls, call => Assert.Equal(ExtractionJob.SystemPrompt, call.Messages[0].Text));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(0, await context.OfferCriteriaChecks.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRunCostIncludesTheJudgesReportedCostAndTheSummaryLogCarriesTheCriteriaCounts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var offer = await SeedAsync(db, "costed", source: key);
        var judge = new FakeCriteriaJudge().On(offer.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0.0004m, null));
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Engineer").ToJsonString(), 0.001));
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, fake, logs: logs, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(0.0014m, summary.TotalCostUsd);
        Assert.Equal(0.0004m, summary.CriteriaJudgeCostUsd);
        Assert.Equal(0.0004m, (await CheckOfAsync(db, offer.Id))?.CostUsd);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.Equal(0.001m, (await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id)).CostUsd);
        }

        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "CriteriaJudgeCostUsd"));
        var state = info.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(0, state["CriteriaDropped"]);
        Assert.Equal(0, state["CriteriaNotChecked"]);
        Assert.Equal(0.0004m, state["CriteriaJudgeCostUsd"]);
    }

    // ---- #295: one check per content hash for the sources of one saved filter -----------------------

    public static TheoryData<string, string> SharedFilterBoards => new()
    {
        { OfferSource.JustJoinItKind, OfferSource.JustJoinItKind },
        { OfferSource.JustJoinItKind, OfferSource.NoFluffJobsKind },
    };

    [Theory]
    [MemberData(nameof(SharedFilterBoards))]
    [Trait("Category", "Integration")]
    public async Task TheSameOfferFromTwoSourcesOfOneFilterIsJudgedOnceAndTheCopyCostsNothing(string kindA, string kindB)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        var keyA = await SeedSourceAsync(db, B2BCriteria(), kindA, filterId, BoardFields(kindA));
        var keyB = await SeedSourceAsync(db, B2BCriteria(), kindB, filterId, BoardFields(kindB));
        var (offerA, offerB) = await SeedSameOfferAsync(db, keyA, keyB);
        var judge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Unclear("c2", 0.6)], 0.0004m, null));
        var answer = ScriptedAnswer.Reply(Answer(offerA, "Engineer").ToJsonString());
        var fake = new ScriptedChatClient().On(offerA.Marker, answer, answer);
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Single(judge.Calls);
        var checkA = await CheckOfAsync(db, offerA.Id);
        var checkB = await CheckOfAsync(db, offerB.Id);
        Assert.NotNull(checkA);
        Assert.NotNull(checkB);
        Assert.Equal(CriteriaCheckOutcome.Checked, checkA.Outcome);
        Assert.Equal((checkA.Outcome, checkA.Verdicts, checkA.ReasonCode), (checkB.Outcome, checkB.Verdicts, checkB.ReasonCode));
        Assert.Equal(offerB.ContentHash, checkB.ContentHash);
        Assert.Equal([0m, 0.0004m], new[] { checkA.CostUsd, checkB.CostUsd }.Order());
        Assert.Equal(0.0004m, summary.CriteriaJudgeCostUsd);
        Assert.Equal((2, 2, 0), (summary.Processed, summary.Succeeded, summary.CriteriaDropped));
    }

    [Theory]
    [MemberData(nameof(SharedFilterBoards))]
    [Trait("Category", "Integration")]
    public async Task ADropOfTheSameOfferFromTwoSourcesOfOneFilterIsJudgedOnceAndDropsBoth(string kindA, string kindB)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        var keyA = await SeedSourceAsync(db, B2BCriteria(), kindA, filterId, BoardFields(kindA));
        var keyB = await SeedSourceAsync(db, B2BCriteria(), kindB, filterId, BoardFields(kindB));
        var (offerA, offerB) = await SeedSameOfferAsync(db, keyA, keyB);
        var judge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0.0004m, null));
        var fake = new ScriptedChatClient();
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Single(judge.Calls);
        Assert.Empty(fake.Calls);
        Assert.Equal(2, summary.CriteriaDropped);
        Assert.Equal(0.0004m, summary.CriteriaJudgeCostUsd);
        await using var context = PostgresContainerFixture.NewContext(db);
        foreach (var offer in new[] { offerA, offerB })
        {
            var check = await CheckOfAsync(db, offer.Id);
            Assert.NotNull(check);
            Assert.Equal((CriteriaCheckOutcome.Dropped, ExtractionJob.FailsHighProbabilityReason), (check.Outcome, check.ReasonCode));
            var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
            Assert.Equal((ExtractionStatus.Failed, "criteria_failed", 0), (outcome.Status, outcome.FailureReason, outcome.Attempts));
            Assert.False(await context.Offers.AnyAsync(o => o.RawOfferId == offer.Id));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferArrivingLaterThroughAnotherSourceOfTheFilterCopiesTheEarlierCheckWithoutJudging()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        var keyA = await SeedSourceAsync(db, B2BCriteria(), OfferSource.JustJoinItKind, filterId);
        var keyB = await SeedSourceAsync(db, B2BCriteria(), OfferSource.NoFluffJobsKind, filterId);
        var offerA = await SeedAsync(db, "first", source: keyA);
        var firstJudge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0.0004m, null));
        var answer = ScriptedAnswer.Reply(Answer(offerA, "Engineer").ToJsonString());
        await using (var first = BuildServices(db, new ScriptedChatClient().On(offerA.Marker, answer), judge: firstJudge))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        var offerB = await SaveAsync(db, offerA.ExternalId, offerA.Marker, offerA.Url, offerA.Payload, keyB);
        var judge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95)], 0.0004m, null));
        await using var services = BuildServices(db, new ScriptedChatClient().On(offerA.Marker, answer), judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(judge.Calls);
        var checkA = await CheckOfAsync(db, offerA.Id);
        var checkB = await CheckOfAsync(db, offerB.Id);
        Assert.NotNull(checkA);
        Assert.NotNull(checkB);
        Assert.Equal((checkA.Outcome, checkA.Verdicts, checkA.ReasonCode, 0m), (checkB.Outcome, checkB.Verdicts, checkB.ReasonCode, checkB.CostUsd));
        Assert.Equal(0m, summary.CriteriaJudgeCostUsd);
    }

    public static TheoryData<string> UnsharedCases => new() { "different filters", "no filter", "different content", "different criteria" };

    [Theory]
    [MemberData(nameof(UnsharedCases))]
    [Trait("Category", "Integration")]
    public async Task OffersOfSourcesThatDontShareAFilterContentAndCriteriaAreEachJudged(string unshared)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        long? filterA = unshared == "no filter" ? null : await SeedFilterAsync(db);
        long? filterB = unshared switch
        {
            "no filter" => null,
            "different filters" => await SeedFilterAsync(db),
            _ => filterA,
        };
        var criteriaB = unshared == "different criteria"
            ? new SourceCriteria([.. B2BCriteria().Criteria, new SourceCriterion("c4", SourceCriterionKind.Skill, "Python")])
            : B2BCriteria();
        var keyA = await SeedSourceAsync(db, B2BCriteria(), OfferSource.JustJoinItKind, filterA);
        var keyB = await SeedSourceAsync(db, criteriaB, OfferSource.JustJoinItKind, filterB);
        var (offerA, offerB) = await SeedSameOfferAsync(db, keyA, keyB);
        if (unshared == "different content")
        {
            offerB = await ReingestAsync(db, offerB, "changed on the second board");
        }

        var verdict = new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0.0004m, null);
        var judge = new FakeCriteriaJudge().On(offerA.Marker, _ => verdict).On(offerB.Marker, _ => verdict);
        var fake = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Answer(offerA, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(2, judge.Calls.Count);
        Assert.Equal(0.0004m, (await CheckOfAsync(db, offerA.Id))?.CostUsd);
        Assert.Equal(0.0004m, (await CheckOfAsync(db, offerB.Id))?.CostUsd);
        Assert.Equal(0.0008m, summary.CriteriaJudgeCostUsd);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACheckMadeUnderTheCriteriaBeforeAnEditIsNotCopied()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        var keyA = await SeedSourceAsync(db, B2BCriteria(), OfferSource.JustJoinItKind, filterId);
        var offerA = await SeedAsync(db, "before-edit", source: keyA);
        var firstJudge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0.0004m, null));
        await using (var first = BuildServices(db, new ScriptedChatClient(), judge: firstJudge))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        var criteriaY = B2BCriteria("B2B or contract of mandate");
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var source = await context.OfferSources.SingleAsync(s => s.ArchiveKey == keyA);
            source.Replace(source.Kind, source.Url, source.Filter, criteriaY.ToJson(), null, OfferSource.NewArchiveKey(), DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        var keyB = await SeedSourceAsync(db, criteriaY, OfferSource.NoFluffJobsKind, filterId);
        var offerB = await SaveAsync(db, offerA.ExternalId, offerA.Marker, offerA.Url, offerA.Payload, keyB);
        var judge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0.0004m, null));
        var fake = new ScriptedChatClient().On(offerA.Marker, ScriptedAnswer.Reply(Answer(offerA, "Engineer").ToJsonString()));
        await using var services = BuildServices(db, fake, judge: judge);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        var (_, judged) = Assert.Single(judge.Calls);
        Assert.Equal("B2B or contract of mandate", judged.Criteria[0].Description);
        var checkB = await CheckOfAsync(db, offerB.Id);
        Assert.NotNull(checkB);
        Assert.Equal((CriteriaCheckOutcome.Checked, 0.0004m), (checkB.Outcome, checkB.CostUsd));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANotCheckedCheckOfTheSameOfferIsNeverCopied()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        var keyA = await SeedSourceAsync(db, B2BCriteria(), OfferSource.JustJoinItKind, filterId);
        var keyB = await SeedSourceAsync(db, B2BCriteria(), OfferSource.NoFluffJobsKind, filterId);
        var offerA = await SeedAsync(db, "unreachable", source: keyA);
        var answer = ScriptedAnswer.Reply(Answer(offerA, "Engineer").ToJsonString());
        var firstJudge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable));
        await using (var first = BuildServices(db, new ScriptedChatClient().On(offerA.Marker, answer), judge: firstJudge))
        {
            await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        }

        Assert.Equal(CriteriaCheckOutcome.NotChecked, (await CheckOfAsync(db, offerA.Id))?.Outcome);
        var offerB = await SaveAsync(db, offerA.ExternalId, offerA.Marker, offerA.Url, offerA.Payload, keyB);
        var judge = new FakeCriteriaJudge().On(offerA.Marker, _ => new CriteriaJudgment([Meets("c1", 0.9), Meets("c2", 0.9)], 0.0004m, null));
        await using var services = BuildServices(db, new ScriptedChatClient().On(offerA.Marker, answer), judge: judge);

        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Single(judge.Calls);
        var checkB = await CheckOfAsync(db, offerB.Id);
        Assert.NotNull(checkB);
        Assert.Equal((CriteriaCheckOutcome.Checked, 0.0004m), (checkB.Outcome, checkB.CostUsd));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoOfferOrCriterionTextAppearsInLogsOrSpansAndTheDroppedSpanCarriesTheCriteriaOutcome()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var criterionMarker = $"criterion-marker-{Guid.NewGuid():N}";
        var key = await SeedSourceAsync(db, B2BCriteria($"B2B contract {criterionMarker}"));
        var dropped = await SeedAsync(db, "dropped", source: key);
        var unjudged = await SeedAsync(db, "unjudged", source: key);
        var judge = new FakeCriteriaJudge()
            .On(dropped.Marker, _ => new CriteriaJudgment([Fails("c1", 0.95), Meets("c2", 0.9)], 0m, null))
            .On(unjudged.Marker, _ => new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable));
        var fake = new ScriptedChatClient().On(unjudged.Marker, ScriptedAnswer.Reply(Answer(unjudged, "Engineer").ToJsonString()));
        var exporter = new CollectingExporter();
        IReadOnlyList<Activity> spans;
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(JobRadarActivitySources.Name)
            .AddProcessor(new SimpleActivityExportProcessor(exporter))
            .Build();
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, fake, logs: logs, judge: judge);

        using (var run = new Activity("extraction-criteria-test-run"))
        {
            run.ActivityTraceFlags = ActivityTraceFlags.Recorded;
            run.Start();
            await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
            run.Stop();
            tracing.ForceFlush();
            spans = [.. exporter.Spans.Where(s => s.TraceId == run.TraceId)];
        }

        var span = Assert.Single(spans, s => s.OperationName == ExtractionJob.SpanName && Equals(s.GetTagItem("jobradar.raw_offer.id"), dropped.Id));
        Assert.Equal("Dropped", span.GetTagItem(ExtractionJob.CriteriaOutcomeTag));
        Assert.Equal(ExtractionJob.FailsHighProbabilityReason, span.GetTagItem(ExtractionJob.CriteriaReasonTag));
        var markers = new[] { dropped.Marker, unjudged.Marker, criterionMarker };
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.All(markers, m => Assert.DoesNotContain(m, text, StringComparison.Ordinal))));
        foreach (var activity in spans)
        {
            var texts = new List<string> { activity.DisplayName, activity.StatusDescription ?? string.Empty };
            texts.AddRange(activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
            foreach (var activityEvent in activity.Events)
            {
                texts.Add(activityEvent.Name);
                texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
            }

            Assert.All(texts, text => Assert.All(markers, m => Assert.DoesNotContain(m, text, StringComparison.Ordinal)));
        }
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

    private sealed record Seeded(long Id, string ExternalId, string Marker, string Url, string Payload, string ContentHash, string Source = Source);

    /// <summary>
    /// A fake criteria judge scripted per payload marker; it records every call. Unscripted offers get an
    /// UnknownAnswerShape failure, so a call nobody expected still shows up in <see cref="Calls"/>.
    /// </summary>
    private sealed class FakeCriteriaJudge : ICriteriaJudge
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string OfferText, SourceCriteria Criteria)> _calls = new();
        private readonly List<(string Marker, Func<SourceCriteria, CriteriaJudgment> Answer)> _scripts = [];

        public List<(string OfferText, SourceCriteria Criteria)> Calls => [.. _calls];

        /// <summary>When set, every call waits in this gate until the test releases it.</summary>
        public CallGate? Gate { get; init; }

        public FakeCriteriaJudge On(string marker, Func<SourceCriteria, CriteriaJudgment> answer)
        {
            _scripts.Add((marker, answer));
            return this;
        }

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _calls.Enqueue((offerText, criteria));
            var script = _scripts.FirstOrDefault(s => offerText.Contains(s.Marker, StringComparison.Ordinal));
            Task<CriteriaJudgment> Answer() => Task.FromResult(script.Answer is null
                ? new CriteriaJudgment([], 0m, CriteriaJudgeFailure.UnknownAnswerShape)
                : script.Answer(criteria));
            return Gate is null ? Answer() : Gate.PassAsync(Answer, cancellationToken);
        }
    }

    private static CriterionVerdict Fails(string id, double probability) =>
        new(id, CriterionVerdictStatus.Answered, CriterionAnswer.Fails, new CriterionProbabilities(1 - probability, probability, 0));

    private static CriterionVerdict Meets(string id, double probability) =>
        new(id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(probability, 1 - probability, 0));

    private static CriterionVerdict Unclear(string id, double probability) =>
        new(id, CriterionVerdictStatus.Answered, CriterionAnswer.Unclear, new CriterionProbabilities(0, 1 - probability, probability));

    /// <summary>B2B contract (c1), remote work (c2) and a salary floor (c3); the floor is never sent to the judge.</summary>
    private static SourceCriteria B2BCriteria(string description = "B2B contract") => new(
    [
        new SourceCriterion("c1", SourceCriterionKind.Contract, description),
        new SourceCriterion("c2", SourceCriterionKind.WorkMode, "Remote work"),
        new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 150 PLN per hour", new SalaryFloor(150m, "PLN", SalaryPeriod.Hour)),
    ]);

    /// <summary>Saves a managed justjoin.it source with <paramref name="criteria"/> (null: none) and returns its archive key.</summary>
    private static async Task<string> SeedSourceAsync(string connectionString, SourceCriteria? criteria, bool enabled = true)
    {
        var key = OfferSource.NewArchiveKey();
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferSources.Add(new OfferSource(
            "Test board", key, OfferSource.JustJoinItKind, "https://justjoin.it/", "made-up filter", enabled, DateTimeOffset.UtcNow, criteria?.ToJson()));
        await context.SaveChangesAsync();
        return key;
    }

    /// <summary>Saves a managed source of <paramref name="kind"/> with <paramref name="criteria"/>, pointed at the saved filter <paramref name="filterId"/> (null: none).</summary>
    private static async Task<string> SeedSourceAsync(string connectionString, SourceCriteria criteria, string kind, long? filterId, SourceCriteria? withBoardFields = null)
    {
        var key = OfferSource.NewArchiveKey();
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var source = new OfferSource("Test board", key, kind, "https://example.test/", "made-up filter", true, DateTimeOffset.UtcNow, (withBoardFields ?? criteria).ToJson());
        context.OfferSources.Add(source);
        await context.SaveChangesAsync();
        if (filterId is { } id)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE offer_sources SET filter_id = {id} WHERE id = {source.Id}");
        }

        return key;
    }

    /// <summary>A saved filter whose criteria are <see cref="B2BCriteria"/>; returns its id.</summary>
    private static async Task<long> SeedFilterAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return (await new SourceFilterStore(context).AddAsync("B2B remote", "Made-up sentence", B2BCriteria().ToJson(), CancellationToken.None)).Id;
    }

    /// <summary><see cref="B2BCriteria"/> with board fields of the kind's board on c1 and c2; their names and values differ per board.</summary>
    private static SourceCriteria BoardFields(string kind)
    {
        var plain = B2BCriteria();
        var (contract, mode) = kind == OfferSource.NoFluffJobsKind
            ? (new BoardField("employment", "b2b", false), new BoardField("remote", "true", true))
            : (new BoardField("employmentTypes", "b2b", true), new BoardField("workplaceType", "remote", true));
        return new SourceCriteria(
        [
            new SourceCriterion("c1", plain.Criteria[0].Kind, plain.Criteria[0].Description, boardField: contract),
            new SourceCriterion("c2", plain.Criteria[1].Kind, plain.Criteria[1].Description, boardField: mode),
            plain.Criteria[2],
        ]);
    }

    /// <summary>Saves one synthetic payload under two archive keys: two raw offers with the same content hash.</summary>
    private static async Task<(Seeded A, Seeded B)> SeedSameOfferAsync(string connectionString, string keyA, string keyB)
    {
        var a = await SeedAsync(connectionString, "shared", source: keyA);
        var b = await SaveAsync(connectionString, a.ExternalId, a.Marker, a.Url, a.Payload, keyB);
        Assert.Equal(a.ContentHash, b.ContentHash);
        return (a, b);
    }

    private static async Task<OfferCriteriaCheck?> CheckOfAsync(string connectionString, long rawOfferId)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.OfferCriteriaChecks.AsNoTracking().SingleOrDefaultAsync(c => c.RawOfferId == rawOfferId);
    }

    private static ServiceProvider BuildServices(
        string connectionString,
        IChatClient extraction,
        int? maxAttempts = null,
        CollectingLoggerProvider? logs = null,
        RecordingHttpHandler? langfuse = null,
        Dictionary<string, string?>? extraSettings = null,
        ICriteriaJudge? judge = null)
    {
        var settings = new Dictionary<string, string?>();
        if (maxAttempts is { } attempts)
        {
            settings["Extraction:MaxAttempts"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        foreach (var (key, value) in extraSettings ?? [])
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<IRawOfferStore, RawOfferStore>();
        services.AddSingleton(TimeProvider.System);
        services.AddKeyedSingleton(LlmSteps.Extraction, extraction);
        services.AddSingleton(judge ?? new FakeCriteriaJudge());
        services.AddJobRadarExtraction(configuration);
        if (langfuse is not null)
        {
            services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => langfuse);
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Langfuse keys and a prompt base URL the fake "Langfuse" handler answers for.</summary>
    private static Dictionary<string, string?> LangfuseSettings(SyntheticLangfuseKeys keys) => new()
    {
        ["Telemetry:Langfuse:PublicKey"] = keys.PublicValue,
        ["Telemetry:Langfuse:SecretKey"] = keys.SecretValue,
        ["Prompts:BaseUrl"] = "https://langfuse.example.test",
    };

    /// <summary>Saves a synthetic raw offer through <see cref="IRawOfferStore"/>; its payload carries a unique marker and its URL.</summary>
    private static async Task<Seeded> SeedAsync(string connectionString, string label, string extra = "", string source = Source)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var marker = $"marker-{Guid.NewGuid():N}";
        var url = $"https://example.test/offers/{externalId}";
        var payload = $$"""{ "externalId": "{{externalId}}", "url": "{{url}}", "content": "Made-up offer for tests {{marker}}. {{extra}}" }""";
        return await SaveAsync(connectionString, externalId, marker, url, payload, source);
    }

    /// <summary>Saves new content under the same raw offer, as ingestion does when an offer changes.</summary>
    private static async Task<Seeded> ReingestAsync(string connectionString, Seeded offer, string change, string? newUrl = null)
    {
        var marker = $"marker-{Guid.NewGuid():N}";
        var url = newUrl ?? offer.Url;
        var payload = $$"""{ "externalId": "{{offer.ExternalId}}", "url": "{{url}}", "content": "Made-up offer for tests {{marker}}, {{change}}." }""";
        var saved = await SaveAsync(connectionString, offer.ExternalId, marker, url, payload, offer.Source);
        Assert.Equal(offer.Id, saved.Id);
        return saved;
    }

    private static async Task<Seeded> SaveAsync(string connectionString, string externalId, string marker, string url, string payload, string source = Source)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(source, externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        return new Seeded(raw.Id, externalId, marker, url, payload, hash, source);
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

    /// <summary>Every stored field and salary range equals <see cref="FullAnswer"/>, read back from the database.</summary>
    private static void AssertStoredAsFullAnswer(Offer stored, Seeded offer)
    {
        Assert.Equal(offer.Id, stored.RawOfferId);
        Assert.Equal("Senior .NET Engineer", stored.Title);
        Assert.Equal(offer.Url, stored.Url);
        Assert.Equal("Example Corp", stored.Company);
        Assert.Equal("senior", stored.Seniority);
        Assert.Equal(["B2B", "UoP"], stored.ContractTypes);
        Assert.Equal("hybrid", stored.WorkMode);
        Assert.Equal(["Warsaw", "Remote Poland"], stored.Locations);
        Assert.Equal(["C#", ".NET", "PostgreSQL"], stored.RequiredSkills);
        Assert.Equal(["Python"], stored.NiceToHaveSkills);
        Assert.Equal(new DateOnly(2026, 12, 1), stored.PostedDate);
        Assert.Null(stored.DedupGroupId);
        Assert.Collection(
            stored.SalaryRanges.OrderBy(r => r.Position),
            r => Assert.Equal((0, "B2B", 180m, (decimal?)220m, "PLN", SalaryPeriod.Hour), (r.Position, r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal((1, "UoP", 20000m, (decimal?)26000m, "PLN", SalaryPeriod.Month), (r.Position, r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal((2, "B2B", 5000m, (decimal?)null, "EUR", SalaryPeriod.Month), (r.Position, r.ContractType, r.Min, r.Max, r.Currency, r.Period)));
    }

    /// <summary>The stored offer equals <see cref="Answer"/>: the title and URL, every nullable field null and every list empty.</summary>
    private static void AssertStoredAsEmptyAnswer(Offer stored, Seeded offer, string title)
    {
        Assert.Equal(offer.Id, stored.RawOfferId);
        Assert.Equal(title, stored.Title);
        Assert.Equal(offer.Url, stored.Url);
        Assert.Null(stored.Company);
        Assert.Null(stored.Seniority);
        Assert.Null(stored.WorkMode);
        Assert.Null(stored.PostedDate);
        Assert.Empty(stored.ContractTypes);
        Assert.Empty(stored.Locations);
        Assert.Empty(stored.RequiredSkills);
        Assert.Empty(stored.NiceToHaveSkills);
        Assert.Empty(stored.SalaryRanges);
    }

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
            .Select(e => $"extraction {e.RawOfferId} {e.ContentHash} {e.Status} {e.Attempts} {e.FailureReason} {e.CostUsd} {e.ExtractedAt:O} {e.EmptyAnswerRetries}"));
        rows.AddRange((await context.OfferCriteriaChecks.AsNoTracking().OrderBy(c => c.RawOfferId).ToListAsync())
            .Select(c => $"check {c.RawOfferId} {c.ContentHash} {c.Outcome} {c.Verdicts} {c.ReasonCode} {c.CostUsd} {c.CheckedAt:O}"));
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
