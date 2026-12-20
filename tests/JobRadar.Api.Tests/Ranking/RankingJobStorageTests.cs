using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Api.Tests.Ranking;

/// <summary>The ranking job against a real Postgres database, a fictional profile file and a scripted ranking model.</summary>
public sealed class RankingJobStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string Source = "fixture";

    private readonly string _directory = Directory.CreateTempSubdirectory("jobradar-ranking-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // ---- AC1: passing canonical offers are scored and stored ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EveryReadyCanonicalOfferThatPassesIsStoredWithTheModelsScoreReasonAndGapsForTheProfileVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var c = await SeedReadyAsync(db, "c");
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(81, "Good fit for retrieval work.", "LangGraph", "Python"), 0.001))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(40, "Partial fit.", "Kotlin"), 0.001))
            .On(c.Marker, ScriptedAnswer.Reply(Answer(0, "No fit."), 0.001));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((3, 3, 0, 0), (summary.Processed, summary.Scored, summary.Failed, summary.Skipped));
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.OfferScores.AsNoTracking().ToListAsync();
        Assert.Equal(3, rows.Count);
        AssertSucceeded(rows.Single(r => r.OfferId == a.OfferId), a, profile.Version, 81, "Good fit for retrieval work.", ["LangGraph", "Python"]);
        AssertSucceeded(rows.Single(r => r.OfferId == b.OfferId), b, profile.Version, 40, "Partial fit.", ["Kotlin"]);
        AssertSucceeded(rows.Single(r => r.OfferId == c.OfferId), c, profile.Version, 0, "No fit.", []);
        Assert.All(rows, row => Assert.Equal(0.001m, row.CostUsd));
    }

    // ---- AC2: rejected offers are never sent ------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferRequiringADealBreakerSkillIsNotSentAndGetsNoRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var rejected = await SeedReadyAsync(db, "rejected", requiredSkills: ["C#", "COBOL"]);
        var passing = await SeedReadyAsync(db, "passing");
        var fake = new ScriptedChatClient()
            .On(rejected.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(passing.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var call = Assert.Single(fake.Calls);
        Assert.Contains(passing.Marker, call.Messages[1].Text, StringComparison.Ordinal);
        Assert.Equal((1, 1), (summary.Rejected, summary.Scored));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.OfferId == rejected.OfferId));
        Assert.True(await context.OfferScores.AnyAsync(s => s.OfferId == passing.OfferId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseStoredSalaryIsBelowTheProfileFloorIsNotSentAndGetsNoRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var underpaid = await SeedReadyAsync(db, "underpaid", salary: new SalaryRange("B2B", 100m, 120m, "PLN", SalaryPeriod.Hour));
        var paid = await SeedReadyAsync(db, "paid", salary: new SalaryRange("B2B", 200m, 240m, "PLN", SalaryPeriod.Hour));
        var fake = new ScriptedChatClient()
            .On(underpaid.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(paid.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.CallsFor(underpaid.Marker));
        Assert.Single(fake.CallsFor(paid.Marker));
        Assert.Equal((1, 1), (summary.Rejected, summary.Scored));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.OfferId == underpaid.OfferId));
    }

    // ---- M1-T9 AC5: the run lists the ids of the offers the hard filter rejected ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheSummaryListsExactlyTheHardFilterRejectedOfferIdsAscendingAndNotSkippedOrIneligibleOffers()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var cobol = await SeedReadyAsync(db, "cobol", requiredSkills: ["COBOL"]);
        var passing = await SeedReadyAsync(db, "passing");
        var underpaid = await SeedReadyAsync(db, "underpaid", salary: new SalaryRange("B2B", 100m, 120m, "PLN", SalaryPeriod.Hour));
        var fake = new ScriptedChatClient().On(passing.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using (var first = BuildServices(db, profile, fake))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        // On the second run: passing is skipped (already scored), a newly seeded rejected offer joins, and an offer
        // whose raw content changed without re-extraction is ineligible.
        var later = await SeedReadyAsync(db, "later", requiredSkills: ["COBOL"]);
        var stale = await SeedReadyAsync(db, "stale", requiredSkills: ["COBOL"]);
        await ReingestAsync(db, stale);
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((3, 1, 1), (summary.Rejected, summary.Skipped, summary.Ineligible));
        Assert.Equal([cobol.OfferId, underpaid.OfferId, later.OfferId], summary.RejectedOfferIds);
        Assert.Equal(summary.Rejected, summary.RejectedOfferIds.Count);
        Assert.DoesNotContain(passing.OfferId, summary.RejectedOfferIds);
        Assert.DoesNotContain(stale.OfferId, summary.RejectedOfferIds);
    }

    // ---- AC3: only canonical offers are sent ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlyTheCanonicalMemberOfAGroupIsSentAndOffersWithoutAGroupAreNot()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var group = Guid.NewGuid();
        var canonical = await SeedReadyAsync(db, "canonical", group: group);
        var duplicate = await SeedReadyAsync(db, "duplicate", group: group);
        var ungrouped = await SeedReadyAsync(db, "ungrouped", group: null, setGroup: false);
        var fake = new ScriptedChatClient()
            .On(canonical.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")))
            .On(duplicate.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")))
            .On(ungrouped.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.True(canonical.OfferId < duplicate.OfferId);
        var call = Assert.Single(fake.Calls);
        Assert.Contains(canonical.Marker, call.Messages[1].Text, StringComparison.Ordinal);
        await using var context = PostgresContainerFixture.NewContext(db);
        var scored = await context.OfferScores.Select(s => s.OfferId).ToListAsync();
        Assert.Equal([canonical.OfferId], scored);
    }

    // ---- AC4: what is sent to the model ---------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheCallCarriesTheProfileDataMarkerAJsonSchemaTheEmbeddedPromptAndThePrivateTextOnlyInTheUserMessage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "sent");
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(55, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var call = Assert.Single(fake.Calls);
        Assert.True(call.ProfileData);
        Assert.True(call.Options.CarriesProfileData());
        var format = Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        Assert.NotNull(format.Schema);
        Assert.Equal(2, call.Messages.Count);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal(EmbeddedPrompt(), call.Messages[0].Text);
        Assert.Equal(ChatRole.User, call.Messages[1].Role);
        var user = call.Messages[1].Text;
        Assert.Contains(profile.CvSummary, user, StringComparison.Ordinal);
        Assert.Contains(profile.MustHave, user, StringComparison.Ordinal);
        Assert.Contains(profile.Preference, user, StringComparison.Ordinal);
        Assert.Contains(offer.Payload, user, StringComparison.Ordinal);
        Assert.Contains(offer.Title, user, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.CvSentinel, call.Messages[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(offer.Marker, call.Messages[0].Text, StringComparison.Ordinal);
    }

    // ---- AC5: the real OpenRouter client sends the privacy policy -------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRealRankingClientSendsZeroDataRetentionAndDeniesDataCollectionWithoutTheMarkerKey()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "privacy");
        var handler = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(
                System.Net.HttpStatusCode.OK,
                RecordingHttpHandler.ChatJson(Answer(64, "Fits.", "Python"), """{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":0.0005}""")),
        };
        await using var services = BuildServicesWithRealClient(db, profile, handler, rankingModel: "fake/ranking-model");

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        var body = JsonDocument.Parse(request.Body).RootElement;
        var provider = body.GetProperty("provider");
        Assert.True(provider.GetProperty("zdr").GetBoolean());
        Assert.Equal("deny", provider.GetProperty("data_collection").GetString());
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
        Assert.Equal(1, summary.Scored);
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == offer.OfferId);
        Assert.Equal((ScoreStatus.Succeeded, (int?)64), (row.Status, row.Score));
    }

    // ---- AC6: no profile or answer text in spans or logs ----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RankingSpansCarryOnlyAllowlistedTagsAndNoSpanOrLogHoldsProfileReasonOrGapsText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var good = await SeedReadyAsync(db, "good");
        var bad = await SeedReadyAsync(db, "bad");
        var reasonSentinel = $"reason-sentinel-{Guid.NewGuid():N}";
        var gapSentinel = $"gap-sentinel-{Guid.NewGuid():N}";
        var badSentinel = $"bad-sentinel-{Guid.NewGuid():N}";
        var fake = new ScriptedChatClient()
            .On(good.Marker, ScriptedAnswer.Reply(Answer(77, $"Fits well. {reasonSentinel}", gapSentinel)))
            .On(bad.Marker, ScriptedAnswer.Reply(Answer(101, $"Out of range. {badSentinel}", badSentinel)));
        var logs = new CollectingLoggerProvider();
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, fake, logs: logs);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((1, 1), (summary.Scored, summary.Failed));
        string[] allowlist =
        [
            RankingJob.OfferIdTag, RankingJob.ProfileVersionTag, RankingJob.StatusTag,
            RankingJob.AttemptsTag, RankingJob.ScoreTag, RankingJob.FailureReasonTag,
        ];
        foreach (var seeded in new[] { good, bad })
        {
            var span = Assert.Single(activities, a => a.OperationName == RankingJob.SpanName && Equals(a.GetTagItem(RankingJob.OfferIdTag), seeded.OfferId));
            Assert.Subset(allowlist.ToHashSet(), span.TagObjects.Select(t => t.Key).ToHashSet());
            Assert.Equal(profile.Version, span.GetTagItem(RankingJob.ProfileVersionTag));
        }

        var forbidden = profile.NonBlankLines
            .Concat([profile.CvSentinel, profile.MustSentinel, profile.PrefSentinel, reasonSentinel, gapSentinel, badSentinel])
            .ToList();
        var texts = new List<string>();
        foreach (var activity in activities)
        {
            texts.Add(activity.DisplayName);
            texts.Add(activity.OperationName);
            texts.Add(activity.StatusDescription ?? string.Empty);
            texts.AddRange(activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
            foreach (var activityEvent in activity.Events)
            {
                texts.Add(activityEvent.Name);
                texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
            }
        }

        texts.AddRange(logs.Entries.SelectMany(e => e.AllText()));
        Assert.NotEmpty(logs.Entries);
        foreach (var text in texts)
        {
            foreach (var secret in forbidden)
            {
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            }
        }
    }

    // ---- AC7: nothing is re-scored without a change ---------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondRunWithoutChangesCallsNoModelAndLeavesEveryScoreRowUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var good = await SeedReadyAsync(db, "good");
        var bad = await SeedReadyAsync(db, "bad");
        var fake = new ScriptedChatClient()
            .On(good.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.", "Rust"), 0.001))
            .On(bad.Marker, ScriptedAnswer.Reply("not json", 0.001));
        await using var services = BuildServices(db, profile, fake);
        var job = services.GetRequiredService<IRankingJob>();
        await job.RunAsync(profile.Snapshot, CancellationToken.None);
        var callsAfterFirst = fake.Calls.Count;
        var before = await ScoreRowsAsync(db);
        Assert.Equal(2, before.Count);

        var summary = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(callsAfterFirst, fake.Calls.Count);
        Assert.Equal(before, await ScoreRowsAsync(db));
        Assert.Equal((0, 0, 0, 2), (summary.Processed, summary.Scored, summary.Failed, summary.Skipped));
        Assert.Null(summary.CostPerThousandOffersUsd);
    }

    // ---- M1-T12 AC3: a repost of an offer shown in a published digest is neither sent nor stored -----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepostJoiningTheGroupOfAPublishedOfferIsNotSentGetsNoRowAndIsNotCountedWhenTheShownOfferStaysCanonical()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var group = Guid.NewGuid();
        var shown = await SeedReadyAsync(db, "shown", group: group);
        await PublishAsync(db, shown);
        var repost = await SeedReadyAsync(db, "repost", group: group);
        var fake = new ScriptedChatClient()
            .On(shown.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(repost.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.True(shown.OfferId < repost.OfferId);
        Assert.Empty(fake.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync());
        Assert.Equal((0, 0, 0, 0, 0), (summary.Processed, summary.Rejected, summary.Ineligible, summary.Skipped, summary.Deferred));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepostThatBecomesTheCanonicalMemberOfAShownGroupIsNotSentAndGetsNoRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var repost = await SeedReadyAsync(db, "repost", setGroup: false);
        var group = Guid.NewGuid();
        var shown = await SeedReadyAsync(db, "shown", group: group);
        await PublishAsync(db, shown);
        await SetGroupAsync(db, repost, group);
        var fake = new ScriptedChatClient()
            .On(shown.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(repost.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.True(repost.OfferId < shown.OfferId);
        Assert.Empty(fake.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync());
        Assert.Equal(0, summary.Processed);
    }

    // ---- M1-T12 AC4: no date cutoff -------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANewCanonicalOfferWithNoPostedDateIsSentAndScored()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var undated = await SeedReadyAsync(db, "undated");
        var fake = new ScriptedChatClient().On(undated.Marker, ScriptedAnswer.Reply(Answer(64, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Null((await context.Offers.AsNoTracking().SingleAsync(o => o.Id == undated.OfferId)).PostedDate);
        Assert.Single(fake.CallsFor(undated.Marker));
        Assert.Equal(1, summary.Scored);
        Assert.True(await context.OfferScores.AnyAsync(s => s.OfferId == undated.OfferId && s.ProfileVersion == profile.Version));
    }

    // ---- AC8: changed content or a new profile version is scored again -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferReExtractedWithNewContentAndRegroupedIsScoredAgainReplacingItsRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var changed = await SeedReadyAsync(db, "changed");
        var other = await SeedReadyAsync(db, "other");
        var firstFake = new ScriptedChatClient()
            .On(changed.Marker, ScriptedAnswer.Reply(Answer(50, "Before.")))
            .On(other.Marker, ScriptedAnswer.Reply(Answer(60, "Other.")));
        await using (var first = BuildServices(db, profile, firstFake))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        var updated = await ReExtractAsync(db, changed, succeeded: true, regroup: true);
        var fake = new ScriptedChatClient()
            .On(updated.Marker, ScriptedAnswer.Reply(Answer(88, "After.", "Go")))
            .On(other.Marker, ScriptedAnswer.Reply(Answer(60, "Other.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var call = Assert.Single(fake.Calls);
        Assert.Contains(updated.Marker, call.Messages[1].Text, StringComparison.Ordinal);
        Assert.Equal((1, 1), (summary.Scored, summary.Skipped));
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = Assert.Single(await context.OfferScores.AsNoTracking().Where(s => s.OfferId == changed.OfferId).ToListAsync());
        AssertSucceeded(row, updated, profile.Version, 88, "After.", ["Go"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANewProfileVersionGetsNewRowsForEveryPassingOfferAndTheOldVersionsRowsRemain()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var oldProfile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var firstFake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(10, "Old A.")))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(20, "Old B.")));
        await using (var first = BuildServices(db, oldProfile, firstFake))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(oldProfile.Snapshot, CancellationToken.None);
        }

        var oldRows = await ScoreRowsAsync(db);
        var newProfile = WriteProfile();
        Assert.NotEqual(oldProfile.Version, newProfile.Version);
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(30, "New A.")))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(40, "New B.")));
        await using var services = BuildServices(db, newProfile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(newProfile.Snapshot, CancellationToken.None);

        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal((2, 0), (summary.Scored, summary.Skipped));
        await using var context = PostgresContainerFixture.NewContext(db);
        var newRows = await context.OfferScores.AsNoTracking().Where(s => s.ProfileVersion == newProfile.Version).ToListAsync();
        AssertSucceeded(newRows.Single(r => r.OfferId == a.OfferId), a, newProfile.Version, 30, "New A.", []);
        AssertSucceeded(newRows.Single(r => r.OfferId == b.OfferId), b, newProfile.Version, 40, "New B.", []);
        var allRows = await ScoreRowsAsync(db);
        Assert.Equal(4, allRows.Count);
        Assert.Subset(allRows.ToHashSet(), oldRows.ToHashSet());
    }

    // ---- AC9: an offer whose current content is not extracted is held back ---------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseReExtractionFailedForItsNewContentIsNotSentAndKeepsItsRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "failed");
        var firstFake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(50, "Before.")));
        await using (var first = BuildServices(db, profile, firstFake))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        var before = await ScoreRowsAsync(db);
        var updated = await ReExtractAsync(db, offer, succeeded: false, regroup: false);
        var fake = new ScriptedChatClient().On(updated.Marker, ScriptedAnswer.Reply(Answer(90, "Never.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Equal(before, await ScoreRowsAsync(db));
        Assert.Equal((1, 0, 0), (summary.Ineligible, summary.Processed, summary.Skipped));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseRawContentChangedButIsNotReExtractedYetIsNotSentAndKeepsItsRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "stale");
        var firstFake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(50, "Before.")));
        await using (var first = BuildServices(db, profile, firstFake))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        var before = await ScoreRowsAsync(db);
        var updated = await ReingestAsync(db, offer);
        var fake = new ScriptedChatClient()
            .On(updated.Marker, ScriptedAnswer.Reply(Answer(90, "Never.")))
            .On(offer.Marker, ScriptedAnswer.Reply(Answer(90, "Never.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Equal(before, await ScoreRowsAsync(db));
        Assert.Equal((1, 0, 0), (summary.Ineligible, summary.Processed, summary.Skipped));
    }

    // ---- AC10: invalid answers on every attempt -------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferAnsweredInvalidlyOnEveryAttemptIsStoredFailedAfterMaxAttemptsAndNotRetriedNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var bad = await SeedReadyAsync(db, "bad");
        var good = await SeedReadyAsync(db, "good");
        var fake = new ScriptedChatClient()
            .On(bad.Marker, ScriptedAnswer.Reply(Answer(101, "Out of range."), 0.001), ScriptedAnswer.Reply("nope", 0.002))
            .On(good.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")));
        await using var services = BuildServices(db, profile, fake, maxAttempts: 2);
        var job = services.GetRequiredService<IRankingJob>();

        var summary = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(2, fake.CallsFor(bad.Marker).Count);
        Assert.Equal((2, 1, 1), (summary.Processed, summary.Scored, summary.Failed));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var row = await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == bad.OfferId);
            Assert.Equal((ScoreStatus.Failed, 2, 0.003m), (row.Status, row.Attempts, row.CostUsd));
            Assert.Equal("answer_not_json", row.FailureReason);
            Assert.Null(row.Score);
            Assert.Null(row.Reason);
            Assert.Null(row.Gaps);
            Assert.Equal(bad.ContentHash, row.ContentHash);
            Assert.Equal(ScoreStatus.Succeeded, (await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == good.OfferId)).Status);
        }

        var calls = fake.Calls.Count;
        var second = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(calls, fake.Calls.Count);
        Assert.Equal((0, 2), (second.Processed, second.Skipped));
    }

    // ---- M1-T11 AC4: an over-limit ranking request is stored as Failed/input_too_large --------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWhoseRankingRequestIsTooLargeIsStoredFailedAfterOneCallAndSkippedWhileUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var big = await SeedReadyAsync(db, "big");
        var good = await SeedReadyAsync(db, "good");
        var fake = new ScriptedChatClient()
            .On(big.Marker, ScriptedAnswer.Throw(new LlmInputTooLargeException(LlmSteps.Ranking, LlmLimits.MaxInputTokensSetting(LlmSteps.Ranking))))
            .On(good.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")));
        await using var services = BuildServices(db, profile, fake, maxAttempts: 3);
        var job = services.GetRequiredService<IRankingJob>();

        var summary = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Single(fake.CallsFor(big.Marker));
        Assert.Equal((2, 1, 1, 0), (summary.Processed, summary.Scored, summary.Failed, summary.Deferred));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var row = await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == big.OfferId);
            Assert.Equal((ScoreStatus.Failed, 1, "input_too_large"), (row.Status, row.Attempts, row.FailureReason));
            Assert.Null(row.CostUsd);
            Assert.Equal(big.ContentHash, row.ContentHash);
            Assert.Equal(ScoreStatus.Succeeded, (await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == good.OfferId)).Status);
        }

        var calls = fake.Calls.Count;
        var second = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(calls, fake.Calls.Count);
        Assert.Equal((0, 2), (second.Processed, second.Skipped));
    }

    // ---- AC11: cost and deferral ----------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheSummaryAndLogReportCostIncludingADeferredOfferWhichIsSentAgainOnTheNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var retried = await SeedReadyAsync(db, "retried");
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var deferred = await SeedReadyAsync(db, "deferred");
        var fake = new ScriptedChatClient()
            .On(retried.Marker, ScriptedAnswer.Reply("nope", 0.001), ScriptedAnswer.Reply(Answer(50, "Retried."), 0.001))
            .On(a.Marker, ScriptedAnswer.Reply(Answer(60, "A."), 0.001))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(70, "B."), 0.001))
            .On(deferred.Marker, ScriptedAnswer.Reply("nope", 0.001), ScriptedAnswer.Throw(new LlmRequestFailedException(502, "error status")));
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, profile, fake, maxAttempts: 2, logs: logs);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((3, 3, 0, 1, 0), (summary.Processed, summary.Scored, summary.Failed, summary.Deferred, summary.CallsWithoutReportedCost));
        // retried 0.001 + 0.001, a 0.001, b 0.001, and the deferred offer's costed invalid answer 0.001.
        Assert.Equal(0.005m, summary.TotalCostUsd);
        Assert.Equal(0.005m / 3 * 1000, summary.CostPerThousandOffersUsd);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var costs = await context.OfferScores.AsNoTracking().ToDictionaryAsync(s => s.OfferId, s => s.CostUsd);
            Assert.Equal(
                new Dictionary<long, decimal?> { [retried.OfferId] = 0.002m, [a.OfferId] = 0.001m, [b.OfferId] = 0.001m },
                costs);
        }

        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "CostPerThousandOffersUsd"));
        var state = info.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(3, state["Processed"]);
        Assert.Equal(1, state["Deferred"]);
        Assert.Equal(0.005m, state["TotalCostUsd"]);
        Assert.Equal(0.005m / 3 * 1000, state["CostPerThousandOffersUsd"]);

        var nextFake = new ScriptedChatClient().On(deferred.Marker, ScriptedAnswer.Reply(Answer(45, "Later.")));
        await using var next = BuildServices(db, profile, nextFake);
        var nextSummary = await next.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Single(nextFake.Calls);
        Assert.Equal((1, 3), (nextSummary.Scored, nextSummary.Skipped));
        await using var reloaded = PostgresContainerFixture.NewContext(db);
        Assert.Equal(45, (await reloaded.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == deferred.OfferId)).Score);
    }

    // ---- AC12: the run stops on a missing model --------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWithABlankRankingModelThrowsNamingTheSettingSendsNothingAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        await SeedReadyAsync(db, "a");
        await SeedReadyAsync(db, "b");
        var handler = new RecordingHttpHandler();
        await using var services = BuildServicesWithRealClient(db, profile, handler, rankingModel: " ");

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Contains("Llm:Steps:Ranking:Model", error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(0, await context.OfferScores.CountAsync());
    }

    // ---- #63 AC5: a closed private-data guard stops a direct call before any profile or database access ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedADirectRunThrowsTheLockWithItsReasonAndTouchesNoProfileModelOrDatabase()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "locked");
        var before = await ScoreRowsAsync(db);
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(50, "Never.")));
        var commands = new CountingCommandInterceptor();
        await using var services = BuildServices(db, profile, fake, open: false, interceptor: commands);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Equal("Private data is locked (Production).", error.Message);
        Assert.Equal(0, commands.Count);
        Assert.Empty(fake.Calls);
        Assert.Equal(before, await ScoreRowsAsync(db));
    }

    // ---- #63 review: local Development is bound to the database each private operation actually uses ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InLocalDevelopmentAConnectionReloadedToANonLocalDatabaseDuringScoringGetsNoPrivateCommand()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "reload");
        var before = await ScoreRowsAsync(db);
        // A remote target (TEST-NET, never reachable) the configuration switches to while the model answers.
        var remote = new NpgsqlConnectionStringBuilder(db) { Host = "192.0.2.10", Timeout = 1 }.ConnectionString;
        var settings = PrivateDataTestSettings.Open();
        settings["ConnectionStrings:JobRadar"] = db;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var opened = new CountingConnectionInterceptor();
        var fake = new ReloadingChatClient(
            new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(77, "Private reason.", "Private gap"))),
            () => configuration["ConnectionStrings:JobRadar"] = remote);
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        // As the app registers it: each resolved context reads the connection string again.
        services.AddDbContext<OfferDbContext>((provider, options) => options
            .UseNpgsql(provider.GetRequiredService<IConfiguration>()["ConnectionStrings:JobRadar"])
            .AddInterceptors(opened));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Development));
        services.AddSingleton<IEnvironmentVariableReader>(new FixedEnvironmentVariables());
        services.AddJobRadarRanking(configuration);
        services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, fake);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Assert.Equal(PrivateDataMode.LocalDevelopment, provider.GetRequiredService<PrivateDataGuard>().Evaluate().Mode);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => provider.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.ConflictingSignals, error.Reason);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(0, opened.OpeningsTo("192.0.2.10"));
        Assert.Equal(before, await ScoreRowsAsync(db));
    }

    // ---- #63 review: no profile-bearing model call once the guard has closed -----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AGuardThatClosesWhileTheModelAnswersInvalidlyStopsTheRetrySoTheProfileIsNotSentAgainAndNothingIsWritten()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "closing");
        var later = await SeedReadyAsync(db, "later");
        var before = await ScoreRowsAsync(db);
        var railway = FixedEnvironmentVariables.Staging();
        // The first answer is invalid, so the job would retry; the deployment turns into production while it arrives.
        var fake = new ReloadingChatClient(
            new ScriptedChatClient()
                .On(offer.Marker, ScriptedAnswer.Reply("not json"), ScriptedAnswer.Reply(Answer(70, "Never.")))
                .On(later.Marker, ScriptedAnswer.Reply(Answer(70, "Never."))),
            () => railway.Set(PrivateDataGuard.EnvironmentNameVariable, "production"));
        await using var services = BuildServices(db, profile, fake, maxAttempts: 3, railway: railway);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(before, await ScoreRowsAsync(db));
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    /// <summary>A ranking model whose answer arrives after the deployment's connection string was changed.</summary>
    private sealed class ReloadingChatClient(ScriptedChatClient inner, Action reload) : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            var response = await inner.GetResponseAsync(messages, options, cancellationToken);
            reload();
            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => inner.Dispose();
    }

    private sealed record TestProfile(string Path, string Version, string CvSummary, string MustHave, string Preference, string CvSentinel, string MustSentinel, string PrefSentinel, IReadOnlyList<string> NonBlankLines, ProfileSnapshot Snapshot);

    private sealed record Seeded(long OfferId, long RawOfferId, string ExternalId, string Marker, string Title, string Payload, string ContentHash);

    /// <summary>Writes a fictional profile with unique sentinels to a new temp file; the version is the SHA-256 of its bytes.</summary>
    private TestProfile WriteProfile()
    {
        var cvSentinel = $"cv-sentinel-{Guid.NewGuid():N}";
        var mustSentinel = $"must-sentinel-{Guid.NewGuid():N}";
        var prefSentinel = $"pref-sentinel-{Guid.NewGuid():N}";
        var cvSummary = $"Ottoline Brackwater (fictional) restores tide clocks for an imaginary harbour. {cvSentinel}";
        var mustHave = $"Ranking work on large text collections {mustSentinel}";
        var preference = $"Teams of five to nine engineers {prefSentinel}";
        var text = $"""
            ## CV summary
            {cvSummary}

            ## Must-haves
            - {mustHave}

            ## Deal-breakers
            - skill: COBOL
            - salary-below: 150 pln/hour

            ## Preferences
            - {preference}

            """;
        var bytes = Encoding.UTF8.GetBytes(text);
        var path = System.IO.Path.Combine(_directory, $"profile-{Guid.NewGuid():N}.md");
        File.WriteAllBytes(path, bytes);
        var version = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return new TestProfile(path, version, cvSummary, mustHave, preference, cvSentinel, mustSentinel, prefSentinel, lines, ProfileSnapshot.FromFile(ProfileParser.Parse(text), version));
    }

    private static ServiceProvider BuildServices(
        string connectionString,
        TestProfile profile,
        IChatClient ranking,
        int? maxAttempts = null,
        CollectingLoggerProvider? logs = null,
        bool open = true,
        CountingCommandInterceptor? interceptor = null,
        FixedEnvironmentVariables? railway = null)
    {
        var services = BaseServices(connectionString, maxAttempts, logs, out _, open, interceptor, railway);
        services.AddKeyedSingleton(LlmSteps.Ranking, ranking);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static ServiceProvider BuildServicesWithRealClient(string connectionString, TestProfile profile, RecordingHttpHandler handler, string rankingModel)
    {
        var services = BaseServices(connectionString, null, null, out var settings);
        settings["Llm:BaseUrl"] = "https://llm.example.test/v1";
        settings["Llm:Steps:Ranking:Model"] = rankingModel;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddJobRadarLlm(configuration);
        services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("ranking")));
        services.AddHttpClient(LlmServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static ServiceCollection BaseServices(
        string connectionString,
        int? maxAttempts,
        CollectingLoggerProvider? logs,
        out Dictionary<string, string?> settings,
        bool open = true,
        CountingCommandInterceptor? interceptor = null,
        FixedEnvironmentVariables? railway = null)
    {
        settings = PrivateDataTestSettings.Open();
        if (maxAttempts is { } attempts)
        {
            settings["Ranking:MaxAttempts"] = attempts.ToString(CultureInfo.InvariantCulture);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton(TimeProvider.System);
        // What a host supplies, and the substituted process environment: staging opens the guard, production keeps it closed.
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddSingleton<IEnvironmentVariableReader>(railway ?? (open ? FixedEnvironmentVariables.Staging() : FixedEnvironmentVariables.Production()));
        services.AddJobRadarRanking(configuration);
        return services;
    }

    /// <summary>
    /// Seeds a raw offer, its extracted offer (in a dedup group unless told otherwise) and a Succeeded extraction
    /// for the raw offer's current content hash. The payload carries a unique marker.
    /// </summary>
    private static async Task<Seeded> SeedReadyAsync(
        string connectionString,
        string label,
        string[]? requiredSkills = null,
        SalaryRange? salary = null,
        Guid? group = null,
        bool setGroup = true)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var marker = $"marker-{Guid.NewGuid():N}";
        var payload = Payload(externalId, marker);
        var hash = Hash(payload);
        var title = $"Synthetic Engineer {label}";
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(Source, externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        var offer = new Offer(title, $"https://example.test/offers/{externalId}", raw.Id)
        {
            Company = "Acme Synthetic",
            Seniority = "senior",
            WorkMode = "remote",
            ContractTypes = ["B2B"],
            RequiredSkills = requiredSkills ?? ["C#"],
            SalaryRanges = salary is null ? [] : [salary],
            DedupGroupId = setGroup ? group ?? Guid.NewGuid() : null,
        };
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, hash, ExtractionStatus.Succeeded, 1, null, 0.001m, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
        return new Seeded(offer.Id, raw.Id, externalId, marker, title, payload, hash);
    }

    /// <summary>Records a committed (published) digest listing <paramref name="offer"/>, as the composer's commit does.</summary>
    private static async Task PublishAsync(string connectionString, Seeded offer)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            WITH digest AS (INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('d', 64), 1) RETURNING id)
            INSERT INTO digest_items (digest_id, offer_id, position, score) SELECT id, @offer, 1, 80 FROM digest;
            """,
            connection);
        command.Parameters.AddWithValue("offer", offer.OfferId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SetGroupAsync(string connectionString, Seeded offer, Guid group)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var stored = await context.Offers.SingleAsync(o => o.Id == offer.OfferId);
        stored.DedupGroupId = group;
        await context.SaveChangesAsync();
    }

    /// <summary>Saves new content under the same raw offer, as ingestion does; extraction state is untouched.</summary>
    private static async Task<Seeded> ReingestAsync(string connectionString, Seeded offer)
    {
        var marker = $"marker-{Guid.NewGuid():N}";
        var payload = Payload(offer.ExternalId, marker);
        var hash = Hash(payload);
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(Source, offer.ExternalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        Assert.Equal(offer.RawOfferId, raw.Id);
        return offer with { Marker = marker, Payload = payload, ContentHash = hash };
    }

    /// <summary>
    /// Re-ingests new content and records its extraction: on success the offer's fields are replaced (which resets
    /// the dedup group) and optionally regrouped; on failure only the outcome is recorded, as the extraction job does.
    /// </summary>
    private static async Task<Seeded> ReExtractAsync(string connectionString, Seeded offer, bool succeeded, bool regroup)
    {
        var updated = await ReingestAsync(connectionString, offer);
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var extraction = await context.OfferExtractions.SingleAsync(e => e.RawOfferId == offer.RawOfferId);
        if (succeeded)
        {
            var stored = await context.Offers.Include(o => o.SalaryRanges).SingleAsync(o => o.Id == offer.OfferId);
            stored.ReplaceExtractedFields(
                stored.Title, stored.Url, stored.Company, stored.Seniority, stored.ContractTypes, [], stored.WorkMode,
                stored.Locations, stored.RequiredSkills, stored.NiceToHaveSkills, stored.PostedDate);
            Assert.Null(stored.DedupGroupId);
            extraction.Record(updated.ContentHash, ExtractionStatus.Succeeded, 1, null, 0.001m, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
            if (regroup)
            {
                stored.DedupGroupId = Guid.NewGuid();
                await context.SaveChangesAsync();
            }
        }
        else
        {
            extraction.Record(updated.ContentHash, ExtractionStatus.Failed, 2, "answer_not_json", 0.002m, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        return updated;
    }

    private static string Payload(string externalId, string marker) =>
        $$"""{ "externalId": "{{externalId}}", "content": "Made-up offer for tests {{marker}}." }""";

    private static string Hash(string payload) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    private static string Answer(int score, string reason, params string[] gaps) => new JsonObject
    {
        ["score"] = score,
        ["reason"] = reason,
        ["gaps"] = new JsonArray(gaps.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray()),
    }.ToJsonString();

    private static void AssertSucceeded(OfferScore row, Seeded offer, string profileVersion, int score, string reason, string[] gaps)
    {
        Assert.Equal((offer.OfferId, profileVersion, offer.ContentHash), (row.OfferId, row.ProfileVersion, row.ContentHash));
        Assert.Equal((ScoreStatus.Succeeded, (int?)score, reason, 1, (string?)null), (row.Status, row.Score, row.Reason, row.Attempts, row.FailureReason));
        Assert.Equal(gaps, row.Gaps);
    }

    private static string EmbeddedPrompt()
    {
        using var stream = typeof(RankingJob).Assembly.GetManifestResourceStream("JobRadar.Core.Ranking.Prompts.ranking.md");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Every column of every offer_scores row, with its row version (<c>xmin</c>) so a rewrite shows.</summary>
    private static async Task<List<string>> ScoreRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT s.xmin::text || ' ' || to_jsonb(s)::text FROM offer_scores s ORDER BY offer_id, profile_version",
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
