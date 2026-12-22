using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Digest;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Ranking;

/// <summary>The ranking job against a real Postgres database, a fictional profile file and a scripted ranking model.</summary>
public sealed class RankingJobStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string Source = "fixture";
    private const string EmbedModel = "synthetic/embed-pinned";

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

    // ---- #245: a source's salary floor rejects in code, next to the profile's hard filter --------------

    /// <summary>The acceptance source's criteria: B2B and at least 100 PLN per hour.</summary>
    private static string B2BAndHundredPerHour() => new SourceCriteria(
    [
        new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B"),
        new SourceCriterion("c2", SourceCriterionKind.SalaryFloor, "at least 100 PLN/h", new JobRadar.Core.Ingestion.SalaryFloor(100m, "PLN", SalaryPeriod.Hour)),
    ]).ToJson();

    private const string B2BMeets = """[{"criterion": "c1", "verdict": "meets", "probability": 0.95}]""";

    /// <summary>Seeds a managed source row and returns its archive key.</summary>
    private static async Task<string> SeedSourceAsync(string connectionString, string kind, string? criteria)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var url = kind == OfferSource.RssKind ? "https://feeds.example.test/jobs.xml" : "https://justjoin.example.test/";
        var source = new OfferSource("Synthetic source", OfferSource.NewArchiveKey(), kind, url, null, true, DateTimeOffset.UtcNow, criteria);
        context.OfferSources.Add(source);
        await context.SaveChangesAsync();
        return source.ArchiveKey;
    }

    private static async Task SeedCheckAsync(string connectionString, Seeded offer, CriteriaCheckOutcome outcome, string? verdicts)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferCriteriaChecks.Add(new OfferCriteriaCheck(offer.RawOfferId, offer.ContentHash, outcome, verdicts, null, null, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    private static SalaryRange PlnMonth(decimal amount) => new("B2B", amount, amount, "PLN", SalaryPeriod.Month);

    private static SalaryRange PlnHour(decimal amount) => new("B2B", amount, amount, "PLN", SalaryPeriod.Hour);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMonthlyRateBelowTheSourcesHourlyFloorIsRejectedWhileAnHourlyOneAboveAndOneWithoutSalaryAreScored()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var key = await SeedSourceAsync(db, OfferSource.JustJoinItKind, B2BAndHundredPerHour());
        var monthly = await SeedReadyAsync(db, "monthly", source: key, salary: PlnMonth(12_000m));
        var hourly = await SeedReadyAsync(db, "hourly", source: key, salary: PlnHour(150m));
        var noSalary = await SeedReadyAsync(db, "no-salary", source: key);
        var euro = await SeedReadyAsync(db, "euro", source: key, salary: new SalaryRange("B2B", 10m, 20m, "EUR", SalaryPeriod.Hour));
        foreach (var offer in new[] { monthly, hourly, noSalary, euro })
        {
            await SeedCheckAsync(db, offer, CriteriaCheckOutcome.Checked, B2BMeets);
        }

        var fake = new ScriptedChatClient()
            .On(monthly.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(hourly.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")))
            .On(noSalary.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")))
            .On(euro.Marker, ScriptedAnswer.Reply(Answer(50, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.CallsFor(monthly.Marker));
        Assert.Single(fake.CallsFor(hourly.Marker));
        Assert.Single(fake.CallsFor(noSalary.Marker));
        Assert.Single(fake.CallsFor(euro.Marker));
        Assert.Equal((1, 3), (summary.Rejected, summary.Scored));
        Assert.Equal([monthly.OfferId], summary.RejectedOfferIds);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.OfferId == monthly.OfferId));
        Assert.Equal(3, await context.OfferScores.CountAsync(s => s.Status == ScoreStatus.Succeeded));
    }

    [Theory]
    [InlineData("configured")]
    [InlineData("rss")]
    [InlineData("no-criteria")]
    [Trait("Category", "Integration")]
    public async Task OffersFromAConfiguredAnRssOrACriteriaLessSourceAreNotRejectedByAnySourceFloor(string kind)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var key = kind switch
        {
            "configured" => Source,
            "rss" => await SeedSourceAsync(db, OfferSource.RssKind, B2BAndHundredPerHour()),
            _ => await SeedSourceAsync(db, OfferSource.JustJoinItKind, null),
        };
        var monthly = await SeedReadyAsync(db, "monthly", source: key, salary: PlnMonth(12_000m));
        var hourly = await SeedReadyAsync(db, "hourly", source: key, salary: PlnHour(150m));
        var noSalary = await SeedReadyAsync(db, "no-salary", source: key);
        var unclear = await SeedReadyAsync(db, "unclear", source: key, salary: PlnHour(150m));
        await SeedCheckAsync(db, unclear, CriteriaCheckOutcome.Checked, """[{"criterion": "c1", "verdict": "unclear", "probability": 0.5}]""");
        var fake = new ScriptedChatClient()
            .On(monthly.Marker, ScriptedAnswer.Reply(Answer(80, "Fits.")))
            .On(hourly.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")))
            .On(noSalary.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")))
            .On(unclear.Marker, ScriptedAnswer.Reply(Answer(50, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((0, 4), (summary.Rejected, summary.Scored));
        Assert.Empty(summary.RejectedOfferIds);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheProfilesHardFilterStillRejectsAnOfferThatPassesItsSourcesFloor()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // The profile rejects the skill COBOL and anything below 150 PLN/hour; the source's floor is 100 PLN/hour.
        var profile = WriteProfile();
        var key = await SeedSourceAsync(db, OfferSource.JustJoinItKind, B2BAndHundredPerHour());
        var cobol = await SeedReadyAsync(db, "cobol", source: key, requiredSkills: ["COBOL"], salary: PlnHour(200m));
        var belowProfile = await SeedReadyAsync(db, "below-profile", source: key, salary: PlnHour(120m));
        var passing = await SeedReadyAsync(db, "passing", source: key, salary: PlnHour(200m));
        foreach (var offer in new[] { cobol, belowProfile, passing })
        {
            await SeedCheckAsync(db, offer, CriteriaCheckOutcome.Checked, B2BMeets);
        }

        var fake = new ScriptedChatClient()
            .On(cobol.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(belowProfile.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(passing.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.CallsFor(cobol.Marker));
        Assert.Empty(fake.CallsFor(belowProfile.Marker));
        Assert.Equal((2, 1), (summary.Rejected, summary.Scored));
        Assert.Equal([cobol.OfferId, belowProfile.OfferId], summary.RejectedOfferIds);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.OfferId == cobol.OfferId || s.OfferId == belowProfile.OfferId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlyTheCanonicalOffersOwnSourceDecidesItsRejectionNotTheSourceOfItsDuplicate()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var withCriteria = await SeedSourceAsync(db, OfferSource.JustJoinItKind, B2BAndHundredPerHour());
        var withoutCriteria = await SeedSourceAsync(db, OfferSource.NoFluffJobsKind, null);
        var strictGroup = Guid.NewGuid();
        var laxGroup = Guid.NewGuid();
        // Canonical members are seeded first (lowest id).
        var strictCanonical = await SeedReadyAsync(db, "strict-canonical", source: withCriteria, salary: PlnMonth(12_000m), group: strictGroup);
        await SeedReadyAsync(db, "strict-duplicate", source: withoutCriteria, salary: PlnMonth(12_000m), group: strictGroup);
        var laxCanonical = await SeedReadyAsync(db, "lax-canonical", source: withoutCriteria, salary: PlnMonth(12_000m), group: laxGroup);
        await SeedReadyAsync(db, "lax-duplicate", source: withCriteria, salary: PlnMonth(12_000m), group: laxGroup);
        await SeedCheckAsync(db, strictCanonical, CriteriaCheckOutcome.Checked, B2BMeets);
        var fake = new ScriptedChatClient()
            .On(strictCanonical.Marker, ScriptedAnswer.Reply(Answer(90, "Should never be asked.")))
            .On(laxCanonical.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.CallsFor(strictCanonical.Marker));
        Assert.Single(fake.CallsFor(laxCanonical.Marker));
        Assert.Equal([strictCanonical.OfferId], summary.RejectedOfferIds);
        Assert.Equal(1, summary.Scored);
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

    // ---- M1-T8 AC1-AC3: the reason language travels as the last part of the user message -------------

    [Theory]
    [InlineData("pl", "Polish")]
    [InlineData("en", "English")]
    [InlineData(null, "Polish")]
    [Trait("Category", "Integration")]
    public async Task TheRankingRequestEndsWithTheOwnersChosenReasonLanguageAndKeepsTheEmbeddedPromptAsTheSystemMessage(string? saved, string expected)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        if (AppSettingsStore.FromCode(saved) is { } language)
        {
            await SetLanguageAsync(db, language);
        }

        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "language");
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(64, "Dobre dopasowanie.", "Python")));
        await using var services = BuildServices(db, profile, fake);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(1, summary.Scored);
        var call = Assert.Single(fake.Calls);
        Assert.Equal(EmbeddedPrompt(), call.Messages[0].Text);
        Assert.EndsWith(
            $"{RankingJob.PayloadEnd}\n{RankingJob.ReasonLanguageStart}\n{expected}\n{RankingJob.ReasonLanguageEnd}",
            call.Messages[1].Text,
            StringComparison.Ordinal);
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = Assert.Single(await context.OfferScores.AsNoTracking().ToListAsync());
        AssertSucceeded(row, offer, profile.Version, 64, "Dobre dopasowanie.", ["Python"]);
    }

    // ---- M1-T8 AC4: switching the language rescores nothing and leaves digests alone ------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SwitchingTheLanguageAfterARunCallsNoModelSkipsTheScoredOffersAndLeavesScoresAndDigestItemsUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SetLanguageAsync(db, AppLanguage.En);
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var firstFake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(81, "Good fit.", "LangGraph")))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(55, "Partial fit.", "Go")));
        await using (var first = BuildServices(db, profile, firstFake))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        var scoresBefore = await ScoreRowsAsync(db);
        await SetLanguageAsync(db, AppLanguage.Pl);
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(10, "Inny powód.")))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(10, "Inny powód.")));
        await using var services = BuildServices(db, profile, fake);
        var job = services.GetRequiredService<IRankingJob>();

        var summary = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Equal((0, 2), (summary.Processed, summary.Skipped));
        Assert.Equal(scoresBefore, await ScoreRowsAsync(db));

        // Once a digest is composed from those rows, a further switch leaves its items and the scores untouched.
        await ComposeDigestAsync(db, profile);
        var itemsBefore = await DigestItemRowsAsync(db);
        Assert.Equal(2, itemsBefore.Count);
        await SetLanguageAsync(db, AppLanguage.En);

        var afterDigest = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Equal(0, afterDigest.Processed);
        Assert.Equal(scoresBefore, await ScoreRowsAsync(db));
        Assert.Equal(itemsBefore, await DigestItemRowsAsync(db));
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
            PromptResolution.NameTag, PromptResolution.VersionTag, PromptResolution.SourceTag,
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

    // ---- M1-T4 AC1: the cascade screens before strong ranking -------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheCascadeOnTheTwoOffersTheScreeningModelRejectsGetRejectedRowsAndOnlyTheThreeOthersAreRanked()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var c = await SeedReadyAsync(db, "c");
        var d = await SeedReadyAsync(db, "d");
        var e = await SeedReadyAsync(db, "e");
        var screening = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(b.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(c.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""))
            .On(d.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""))
            .On(e.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""));
        var ranking = new ScriptedChatClient()
            .On(c.Marker, ScriptedAnswer.Reply(Answer(70, "C fits.")))
            .On(d.Marker, ScriptedAnswer.Reply(Answer(60, "D fits.")))
            .On(e.Marker, ScriptedAnswer.Reply(Answer(50, "E fits.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(5, screening.Calls.Count);
        Assert.Equal(3, ranking.Calls.Count);
        Assert.Empty(ranking.CallsFor(a.Marker));
        Assert.Empty(ranking.CallsFor(b.Marker));
        Assert.Single(ranking.CallsFor(c.Marker));
        Assert.Single(ranking.CallsFor(d.Marker));
        Assert.Single(ranking.CallsFor(e.Marker));
        Assert.Equal((5, 3, 2), (summary.Processed, summary.Scored, summary.ScreenedOut));
        Assert.Equal([a.OfferId, b.OfferId], summary.ScreenedOutOfferIds);
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.OfferScores.AsNoTracking().ToListAsync();
        Assert.Equal(5, rows.Count);
        foreach (var rejected in new[] { a, b })
        {
            var row = rows.Single(r => r.OfferId == rejected.OfferId);
            Assert.Equal((ScoreStatus.Rejected, (int?)null, (string?)null, 1, (string?)null), (row.Status, row.Score, row.Reason, row.Attempts, row.FailureReason));
            Assert.Null(row.Gaps);
            Assert.Equal(rejected.ContentHash, row.ContentHash);
            Assert.Equal(profile.Version, row.ProfileVersion);
        }

        // The stored column value is the string 'Rejected'.
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT status FROM offer_scores WHERE offer_id = @id", connection);
        command.Parameters.AddWithValue("id", a.OfferId);
        Assert.Equal("Rejected", (string?)await command.ExecuteScalarAsync());
    }

    // ---- M1-T4 AC2: Rejected rows count as done ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondCascadeRunWithoutChangesCallsNeitherModelAndSkipsAllFiveOffers()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var c = await SeedReadyAsync(db, "c");
        var d = await SeedReadyAsync(db, "d");
        var e = await SeedReadyAsync(db, "e");
        var screening = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(b.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(c.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""))
            .On(d.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""))
            .On(e.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""));
        var ranking = new ScriptedChatClient()
            .On(c.Marker, ScriptedAnswer.Reply(Answer(70, "C fits.")))
            .On(d.Marker, ScriptedAnswer.Reply(Answer(60, "D fits.")))
            .On(e.Marker, ScriptedAnswer.Reply(Answer(50, "E fits.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);
        var job = services.GetRequiredService<IRankingJob>();
        await job.RunAsync(profile.Snapshot, CancellationToken.None);
        var screeningCalls = screening.Calls.Count;
        var rankingCalls = ranking.Calls.Count;

        var summary = await job.RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(screeningCalls, screening.Calls.Count);
        Assert.Equal(rankingCalls, ranking.Calls.Count);
        Assert.Equal((0, 0, 0, 5), (summary.Processed, summary.Scored, summary.ScreenedOut, summary.Skipped));
    }

    // ---- M1-T8 AC6: screening requests carry no language part ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheCascadeOnTheScreeningRequestHasNoLanguagePartAndTheRankingRequestAsksForPolish()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SetLanguageAsync(db, AppLanguage.Pl);
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "cascade-language");
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(70, "Pasuje.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var screened = Assert.Single(screening.Calls).Messages[1].Text;
        Assert.EndsWith($"\n{RankingJob.PayloadEnd}", screened, StringComparison.Ordinal);
        Assert.DoesNotContain(RankingJob.ReasonLanguageStart, screened, StringComparison.Ordinal);
        Assert.EndsWith(
            $"{RankingJob.PayloadEnd}\n{RankingJob.ReasonLanguageStart}\nPolish\n{RankingJob.ReasonLanguageEnd}",
            Assert.Single(ranking.Calls).Messages[1].Text,
            StringComparison.Ordinal);
    }

    // ---- M1-T4 AC3: an invalid screening answer falls through after one call ------------------------------

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"fit":"no"}""")]
    [InlineData("{\"fit\":\"\\ud800\"}")]
    [InlineData("""{"fit":"reject","fit":"maybe"}""")]
    [InlineData("""{"fit":"reject","note":"an obvious misfit"}""")]
    [Trait("Category", "Integration")]
    public async Task AnInvalidScreeningAnswerSendsTheOfferToRankingAfterOneScreeningCall(string answer)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "invalid");
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(answer));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Single(screening.CallsFor(offer.Marker));
        Assert.Single(ranking.CallsFor(offer.Marker));
        Assert.Equal((1, 0), (summary.Scored, summary.ScreenedOut));
        Assert.Empty(summary.ScreenedOutOfferIds);
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == offer.OfferId);
        Assert.Equal((ScoreStatus.Succeeded, (int?)60), (row.Status, row.Score));
    }

    // ---- M1-T4 AC4: a failed or over-limit screening request falls through --------------------------------

    [Theory]
    [InlineData("request-failed")]
    [InlineData("input-too-large")]
    [Trait("Category", "Integration")]
    public async Task AFailedOrOverLimitScreeningRequestSendsTheOfferToRankingAndWritesNoRejectedRow(string failure)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "failed");
        Exception exception = failure switch
        {
            "request-failed" => new LlmRequestFailedException(502, "error status"),
            _ => new LlmInputTooLargeException(LlmSteps.Screening, LlmLimits.MaxInputTokensSetting(LlmSteps.Screening)),
        };
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Throw(exception));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Single(screening.CallsFor(offer.Marker));
        Assert.Single(ranking.CallsFor(offer.Marker));
        Assert.Equal((1, 0), (summary.Scored, summary.ScreenedOut));
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == offer.OfferId);
        Assert.Equal(ScoreStatus.Succeeded, row.Status);
    }

    // ---- M1-T4 AC12: a screening model that is not configured stops the run -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScreeningModelThatIsNotConfiguredStopsTheRunWithoutRankingOrARow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "unconfigured");
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Throw(new LlmNotConfiguredException("Llm:Steps:Screening:Model", "is blank")));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Never.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        await Assert.ThrowsAsync<LlmNotConfiguredException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Single(screening.Calls);
        Assert.Empty(ranking.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync());
    }

    // ---- M1-T4 AC11: the guard is checked before every screening call --------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AGuardThatClosesAfterARejectedRowIsSavedStopsTheRunBeforeTheNextOfferIsScreened()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var railway = FixedEnvironmentVariables.Staging();
        var screening = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(b.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""));
        var ranking = new ScriptedChatClient();
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true, interceptor: new CloseGuardAfterFirstScoreWrite(railway), railway: railway);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        var call = Assert.Single(screening.Calls);
        Assert.Contains(a.Marker, call.Messages[1].Text, StringComparison.Ordinal);
        Assert.Empty(ranking.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(ScoreStatus.Rejected, (await context.OfferScores.AsNoTracking().SingleAsync(s => s.OfferId == a.OfferId)).Status);
        Assert.False(await context.OfferScores.AnyAsync(s => s.OfferId == b.OfferId));
    }

    // ---- M1-T4 AC5: what the screening call carries ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheScreeningCallCarriesTheMarkerAFitEnumSchemaTheEmbeddedScreeningPromptAndPrivateTextOnlyInTheUserMessage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "screened");
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var call = Assert.Single(screening.Calls);
        Assert.True(call.ProfileData);
        Assert.True(call.Options.CarriesProfileData());
        var format = Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        Assert.NotNull(format.Schema);
        var schema = format.Schema.Value;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal(["fit"], schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        var fit = schema.GetProperty("properties").GetProperty("fit");
        Assert.Equal(["reject", "maybe"], fit.GetProperty("enum").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(2, call.Messages.Count);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal(EmbeddedScreeningPrompt(), call.Messages[0].Text);
        Assert.Equal(ChatRole.User, call.Messages[1].Role);
        var user = call.Messages[1].Text;
        Assert.Contains(profile.CvSummary, user, StringComparison.Ordinal);
        Assert.Contains(profile.MustHave, user, StringComparison.Ordinal);
        Assert.Contains(profile.Preference, user, StringComparison.Ordinal);
        Assert.Contains(offer.Payload, user, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.CvSentinel, call.Messages[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(offer.Marker, call.Messages[0].Text, StringComparison.Ordinal);
    }

    // ---- M1-T4 AC7: with the cascade off nothing changes ------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task WithTheCascadeAbsentOrOffTheScreeningClientIsNeverCalledAndEveryPassingOfferIsRanked(bool? cascade)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var screening = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""{"fit":"reject"}"""));
        var ranking = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(70, "A fits.")))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(60, "B fits.")));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: cascade);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Empty(screening.Calls);
        Assert.Equal(2, ranking.Calls.Count);
        Assert.Equal((2, 0, 0m), (summary.Scored, summary.ScreenedOut, summary.ScreeningCostUsd));
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.OfferScores.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(ScoreStatus.Succeeded, row.Status));
    }

    // ---- M1-T4 AC8: screening cost in the totals, the rows and the log ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScreeningCostsAreSummedIntoTheRunTotalsTheRejectedRowsAndTheSummaryLog()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var c = await SeedReadyAsync(db, "c");
        var d = await SeedReadyAsync(db, "d");
        var e = await SeedReadyAsync(db, "e");
        var screening = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}""", 0.0001))
            .On(b.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}""", 0.0001))
            .On(c.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}""", 0.0001))
            .On(d.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}""", 0.0001))
            .On(e.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}""", 0.0001));
        var ranking = new ScriptedChatClient()
            .On(c.Marker, ScriptedAnswer.Reply(Answer(70, "C fits."), 0.001))
            .On(d.Marker, ScriptedAnswer.Reply(Answer(60, "D fits."), 0.001))
            .On(e.Marker, ScriptedAnswer.Reply(Answer(50, "E fits."), 0.001));
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, profile, ranking, logs: logs, screening: screening, cascade: true);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(0.0005m, summary.ScreeningCostUsd);
        Assert.Equal(0.0035m, summary.TotalCostUsd);
        Assert.Equal(0, summary.CallsWithoutReportedCost);
        await using var context = PostgresContainerFixture.NewContext(db);
        var costs = await context.OfferScores.AsNoTracking().ToDictionaryAsync(s => s.OfferId, s => s.CostUsd);
        Assert.Equal(0.0001m, costs[a.OfferId]);
        Assert.Equal(0.0001m, costs[b.OfferId]);
        Assert.Equal(0.001m, costs[c.OfferId]);
        Assert.Equal(0.001m, costs[d.OfferId]);
        Assert.Equal(0.001m, costs[e.OfferId]);
        var info = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Information && entry.State.Any(p => p.Key == "ScreenedOut"));
        var state = info.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(2, state["ScreenedOut"]);
        Assert.Equal(0.0005m, state["ScreeningCostUsd"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScreeningReplyWithoutACostCountsAsACallWithoutReportedCostAndLeavesItsRejectedRowsCostNull()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var a = await SeedReadyAsync(db, "a");
        var b = await SeedReadyAsync(db, "b");
        var screening = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(b.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}""", 0.0001));
        var ranking = new ScriptedChatClient().On(b.Marker, ScriptedAnswer.Reply(Answer(60, "B fits."), 0.001));
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(1, summary.CallsWithoutReportedCost);
        Assert.Equal(0.0001m, summary.ScreeningCostUsd);
        Assert.Equal(0.0011m, summary.TotalCostUsd);
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.OfferScores.AsNoTracking().ToDictionaryAsync(s => s.OfferId, s => s);
        Assert.Equal(ScoreStatus.Rejected, rows[a.OfferId].Status);
        Assert.Null(rows[a.OfferId].CostUsd);
        Assert.Equal(0.001m, rows[b.OfferId].CostUsd);
    }

    // ---- M1-T4 AC9: screening spans and logs stay content-free ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScreeningSpansCarryOnlyTheOfferIdProfileVersionAndOutcomeAndNoSpanOrLogHoldsPrivateOrAnswerText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var rejected = await SeedReadyAsync(db, "rejected");
        var maybe = await SeedReadyAsync(db, "maybe");
        var extra = await SeedReadyAsync(db, "extra");
        var extraSentinel = $"screen-extra-sentinel-{Guid.NewGuid():N}";
        var reasonSentinel = $"reason-sentinel-{Guid.NewGuid():N}";
        var screening = new ScriptedChatClient()
            .On(rejected.Marker, ScriptedAnswer.Reply("""{"fit":"reject"}"""))
            .On(maybe.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""))
            .On(extra.Marker, ScriptedAnswer.Reply($"{{\"fit\":\"reject\",\"note\":\"{extraSentinel}\"}}"));
        var ranking = new ScriptedChatClient()
            .On(maybe.Marker, ScriptedAnswer.Reply(Answer(70, $"Fits well. {reasonSentinel}")))
            .On(extra.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        var logs = new CollectingLoggerProvider();
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, ranking, logs: logs, screening: screening, cascade: true);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((1, 2), (summary.ScreenedOut, summary.Scored));
        string[] allowlist =
        [
            RankingJob.OfferIdTag, RankingJob.ProfileVersionTag, OfferScreen.OutcomeTag,
            PromptResolution.NameTag, PromptResolution.VersionTag, PromptResolution.SourceTag,
        ];
        foreach (var (seeded, outcome) in new[] { (rejected, "reject"), (maybe, "maybe"), (extra, "answer_extra_property") })
        {
            var span = Assert.Single(activities, a => a.OperationName == OfferScreen.SpanName && Equals(a.GetTagItem(RankingJob.OfferIdTag), seeded.OfferId));
            Assert.Subset(allowlist.ToHashSet(), span.TagObjects.Select(t => t.Key).ToHashSet());
            Assert.Equal(profile.Version, span.GetTagItem(RankingJob.ProfileVersionTag));
            Assert.Equal(outcome, span.GetTagItem(OfferScreen.OutcomeTag));
        }

        var forbidden = profile.NonBlankLines
            .Concat([profile.CvSentinel, profile.MustSentinel, profile.PrefSentinel, extraSentinel, reasonSentinel, rejected.Marker, maybe.Marker, extra.Marker])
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

    // ---- M1-T7 AC2, AC4: the ranking prompt comes from Langfuse, with the embedded copy as fallback ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseRankingPromptIsSentAsTheSystemMessageAndTaggedByNameVersionAndSourceOnTheOfferSpan()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "langfuse");
        var keys = SyntheticLangfuseKeys.Create("ranking-prompt");
        var langfuse = new RecordingHttpHandler { Respond = _ => FakeLangfuse.TextPrompt("ranking", 3, "LF ranking text") };
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, fake, langfuse: langfuse, extraSettings: LangfuseSettings(keys));

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(1, summary.Scored);
        var span = Assert.Single(activities, a => a.OperationName == RankingJob.SpanName && Equals(a.GetTagItem(RankingJob.OfferIdTag), offer.OfferId));
        Assert.Equal("ranking", span.GetTagItem(PromptResolution.NameTag));
        Assert.Equal(3, span.GetTagItem(PromptResolution.VersionTag));
        Assert.Equal("langfuse", span.GetTagItem(PromptResolution.SourceTag));
        Assert.All(activities, a => Assert.All(a.TagObjects, t =>
            Assert.DoesNotContain("LF ranking text", Convert.ToString(t.Value, CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal)));
        var call = Assert.Single(fake.Calls);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal("LF ranking text", call.Messages[0].Text);
        Assert.Equal(keys.Authorization, Assert.Single(langfuse.Requests).Authorization);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseFailureSendsTheEmbeddedRankingPromptTagsTheSpanEmbeddedAndLogsNoResponseBody()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "langfuse-down");
        var keys = SyntheticLangfuseKeys.Create("ranking-prompt-down");
        var sentinel = $"body-sentinel-{Guid.NewGuid():N}";
        var langfuse = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(System.Net.HttpStatusCode.InternalServerError, $"{{\"error\":\"{sentinel}\"}}"),
        };
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        var logs = new CollectingLoggerProvider();
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, fake, logs: logs, langfuse: langfuse, extraSettings: LangfuseSettings(keys));

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(1, summary.Scored);
        var span = Assert.Single(activities, a => a.OperationName == RankingJob.SpanName && Equals(a.GetTagItem(RankingJob.OfferIdTag), offer.OfferId));
        Assert.Equal("ranking", span.GetTagItem(PromptResolution.NameTag));
        Assert.Equal("embedded", span.GetTagItem(PromptResolution.VersionTag));
        Assert.Equal("embedded", span.GetTagItem(PromptResolution.SourceTag));
        Assert.Equal(RankingJob.SystemPrompt, Assert.Single(fake.Calls).Messages[0].Text);
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal)));
    }

    // ---- M1-T7 AC3, AC4: the screening prompt comes from Langfuse too ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseScreeningPromptIsSentAsTheSystemMessageAndTaggedByNameVersionAndSourceOnTheScreeningSpan()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "langfuse-screen");
        var keys = SyntheticLangfuseKeys.Create("screening-prompt");
        var langfuse = new RecordingHttpHandler
        {
            Respond = request => request.Uri?.AbsolutePath.EndsWith("/screening", StringComparison.Ordinal) == true
                ? FakeLangfuse.TextPrompt("screening", 5, "LF screening text")
                : FakeLangfuse.TextPrompt("ranking", 3, "LF ranking text"),
        };
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true, langfuse: langfuse, extraSettings: LangfuseSettings(keys));

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((1, 0), (summary.Scored, summary.ScreenedOut));
        var span = Assert.Single(activities, a => a.OperationName == OfferScreen.SpanName && Equals(a.GetTagItem(RankingJob.OfferIdTag), offer.OfferId));
        Assert.Equal("screening", span.GetTagItem(PromptResolution.NameTag));
        Assert.Equal(5, span.GetTagItem(PromptResolution.VersionTag));
        Assert.Equal("langfuse", span.GetTagItem(PromptResolution.SourceTag));
        Assert.All(activities, a => Assert.All(a.TagObjects, t =>
        {
            var text = Convert.ToString(t.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            Assert.DoesNotContain("LF screening text", text, StringComparison.Ordinal);
            Assert.DoesNotContain("LF ranking text", text, StringComparison.Ordinal);
        }));
        Assert.Equal("LF screening text", Assert.Single(screening.Calls).Messages[0].Text);
        Assert.Equal("LF ranking text", Assert.Single(ranking.Calls).Messages[0].Text);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseFailureSendsTheEmbeddedScreeningPromptTagsTheSpanEmbeddedAndScreeningCompletes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offer = await SeedReadyAsync(db, "langfuse-screen-down");
        var keys = SyntheticLangfuseKeys.Create("screening-prompt-down");
        var langfuse = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(System.Net.HttpStatusCode.InternalServerError, "{}"),
        };
        var screening = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply("""{"fit":"maybe"}"""));
        var ranking = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, ranking, screening: screening, cascade: true, langfuse: langfuse, extraSettings: LangfuseSettings(keys));

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((1, 0), (summary.Scored, summary.ScreenedOut));
        var span = Assert.Single(activities, a => a.OperationName == OfferScreen.SpanName && Equals(a.GetTagItem(RankingJob.OfferIdTag), offer.OfferId));
        Assert.Equal("screening", span.GetTagItem(PromptResolution.NameTag));
        Assert.Equal("embedded", span.GetTagItem(PromptResolution.VersionTag));
        Assert.Equal("embedded", span.GetTagItem(PromptResolution.SourceTag));
        Assert.Equal(OfferScreen.SystemPrompt, Assert.Single(screening.Calls).Messages[0].Text);
        Assert.Equal(RankingJob.SystemPrompt, Assert.Single(ranking.Calls).Messages[0].Text);
    }

    // ---- M1-T3 AC1: the prefilter keeps only the nearest N ----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPrefilterTopNThreeOnlyTheThreeNearestOffersAreRankedAndTheSummaryReportsPrefilteredSeven()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var fake = RankingForAll(offers);
        // The three nearest sit at non-consecutive ids and include the last-seeded (highest-id) offer, so a job
        // that kept the three lowest ids regardless of similarity would fail this test.
        var nearest = new[] { offers[1], offers[4], offers[9] };
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .On(offers[1].Marker, Unit(0))
            .On(offers[4].Marker, Near(1f))
            .On(offers[9].Marker, Near(2f));
        var axis = 2;
        foreach (var offer in offers.Except(nearest))
        {
            embeddings.On(offer.Marker, Unit(axis++));
        }

        await using var services = BuildServices(db, profile, fake, prefilterTopN: 3, embeddings: embeddings);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(3, fake.Calls.Count);
        foreach (var kept in nearest)
        {
            Assert.Single(fake.CallsFor(kept.Marker));
        }

        foreach (var cut in offers.Except(nearest))
        {
            Assert.Empty(fake.CallsFor(cut.Marker));
        }

        Assert.Equal((3, 3, 7), (summary.Processed, summary.Scored, summary.Prefiltered));
        await using var context = PostgresContainerFixture.NewContext(db);
        var succeededIds = await context.OfferScores.Where(s => s.Status == ScoreStatus.Succeeded).Select(s => s.OfferId).OrderBy(id => id).ToListAsync();
        Assert.Equal(nearest.Select(o => o.OfferId).OrderBy(id => id).ToList(), succeededIds);
    }

    // ---- M1-T3 AC2: the cut rows survive a PostgreSQL write ----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheCutOffersGetOneDoneCutRowEachWithNullScoreReasonGapsFailureReasonAndCostAndZeroAttempts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var fake = RankingForAll(offers);
        await using var services = BuildServices(db, profile, fake, prefilterTopN: 3, embeddings: PrefilterEmbeddings(profile, offers));

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.OfferScores.AsNoTracking().Where(s => s.Status == ScoreStatus.Cut).ToListAsync();
        Assert.Equal(7, rows.Count);
        foreach (var cut in offers.Skip(3))
        {
            var row = rows.Single(r => r.OfferId == cut.OfferId);
            Assert.Equal(profile.Version, row.ProfileVersion);
            Assert.Equal(cut.ContentHash, row.ContentHash);
            Assert.Equal((ScoreStatus.Cut, (int?)null, (string?)null, 0, (string?)null, (decimal?)null), (row.Status, row.Score, row.Reason, row.Attempts, row.FailureReason, row.CostUsd));
            Assert.Null(row.Gaps);
        }

        // The stored column value is the string 'Cut', within varchar(10).
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT status FROM offer_scores WHERE offer_id = @id", connection);
        command.Parameters.AddWithValue("id", offers[9].OfferId);
        Assert.Equal("Cut", (string?)await command.ExecuteScalarAsync());
    }

    // ---- M1-T3 AC3: cut offers are done and never refill later slots --------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondRunScoresOnlyNewOffersAgainstTheSlotsAndLeavesEveryEarlierRowUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        await using (var first = BuildServices(db, profile, RankingForAll(offers), prefilterTopN: 3, embeddings: PrefilterEmbeddings(profile, offers)))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        var before = await ScoreRowsAsync(db);
        Assert.Equal(10, before.Count);
        var fresh = new List<Seeded>();
        foreach (var label in new[] { "new-d", "new-e", "new-f", "new-g" })
        {
            fresh.Add(await SeedReadyAsync(db, label));
        }

        var fake = RankingForAll(fresh);
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .On(fresh[0].Marker, Unit(0))
            .On(fresh[1].Marker, Near(1f))
            .On(fresh[2].Marker, Unit(5))
            .On(fresh[3].Marker, Unit(6));
        await using var services = BuildServices(db, profile, fake, prefilterTopN: 3, embeddings: embeddings);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((3, 3, 1, 10), (summary.Processed, summary.Scored, summary.Prefiltered, summary.Skipped));
        Assert.Equal(3, fake.Calls.Count);
        Assert.Single(fake.CallsFor(fresh[0].Marker));
        Assert.Single(fake.CallsFor(fresh[1].Marker));
        Assert.Single(fake.CallsFor(fresh[2].Marker));
        Assert.Empty(fake.CallsFor(fresh[3].Marker));
        // Only the 4 new offers were embedded; the stored profile embedding was reused.
        Assert.Empty(embeddings.InputsFor(profile.PrefSentinel));
        Assert.Equal(4, embeddings.Inputs.Count);
        var after = await ScoreRowsAsync(db);
        Assert.Equal(14, after.Count);
        Assert.Equal(before, after.Take(10).ToList());
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(1, await context.ProfileEmbeddings.CountAsync());
    }

    // ---- M1-T3 AC4: the profile embedding call carries the marker ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheProfileIsEmbeddedOnceWithTheProfileDataMarkerAndStoredForTheVersionAndPinnedModel()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var embeddings = PrefilterEmbeddings(profile, offers);
        await using var services = BuildServices(db, profile, RankingForAll(offers), prefilterTopN: 3, embeddings: embeddings);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        var profileCall = Assert.Single(embeddings.Calls, c => c.Inputs.Any(i => i.Contains(profile.PrefSentinel, StringComparison.Ordinal)));
        Assert.True(profileCall.ProfileData);
        var input = Assert.Single(profileCall.Inputs);
        Assert.Contains(RankingJob.CvSummaryStart, input, StringComparison.Ordinal);
        Assert.Contains(profile.CvSummary, input, StringComparison.Ordinal);
        Assert.Contains(RankingJob.PreferencesStart, input, StringComparison.Ordinal);
        Assert.Contains(profile.Preference, input, StringComparison.Ordinal);
        Assert.All(embeddings.Calls.Where(c => !c.ProfileData), c => Assert.All(c.Inputs, i => Assert.DoesNotContain(profile.PrefSentinel, i, StringComparison.Ordinal)));
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = await context.ProfileEmbeddings.AsNoTracking().SingleAsync(p => p.ProfileVersion == profile.Version && p.Model == EmbedModel);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input))), row.TextHash);
        Assert.Equal(OfferEmbedding.SearchDimensions, row.Embedding.Memory.Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStoredProfileEmbeddingWithAnotherTextHashIsEmbeddedAgainAndReplaced()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        await using (var seed = PostgresContainerFixture.NewContext(db))
        {
            seed.ProfileEmbeddings.Add(new ProfileEmbedding(profile.Version, EmbedModel, new string('f', 64), new Vector(Unit(9)), DateTimeOffset.UtcNow));
            await seed.SaveChangesAsync();
        }

        var embeddings = PrefilterEmbeddings(profile, offers);
        await using var services = BuildServices(db, profile, RankingForAll(offers), prefilterTopN: 3, embeddings: embeddings);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Single(embeddings.InputsFor(profile.PrefSentinel));
        await using var context = PostgresContainerFixture.NewContext(db);
        var row = await context.ProfileEmbeddings.AsNoTracking().SingleAsync(p => p.ProfileVersion == profile.Version && p.Model == EmbedModel);
        Assert.NotEqual(new string('f', 64), row.TextHash);
    }

    // ---- M1-T3 AC5: a new profile version re-embeds, the old row stays ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANewProfileVersionEmbedsTheProfileOnceMoreAndKeepsTheOldVersionsRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        await using (var first = BuildServices(db, profile, RankingForAll(offers), prefilterTopN: 3, embeddings: PrefilterEmbeddings(profile, offers)))
        {
            await first.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);
        }

        var newProfile = WriteProfile();
        Assert.NotEqual(profile.Version, newProfile.Version);
        var embeddings = PrefilterEmbeddings(newProfile, offers);
        await using var services = BuildServices(db, newProfile, RankingForAll(offers), prefilterTopN: 3, embeddings: embeddings);

        await services.GetRequiredService<IRankingJob>().RunAsync(newProfile.Snapshot, CancellationToken.None);

        Assert.Single(embeddings.InputsFor(newProfile.PrefSentinel));
        Assert.Empty(embeddings.InputsFor(profile.PrefSentinel));
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.ProfileEmbeddings.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.ProfileVersion == profile.Version);
        Assert.Contains(rows, r => r.ProfileVersion == newProfile.Version);
    }

    // ---- M1-T3 AC6: only offers without a current embedding are embedded --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExactlyTheOffersWithoutACurrentEmbeddingAreEmbeddedWithoutTheMarkerAndBecomeCurrent()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        for (var i = 0; i < 3; i++)
        {
            await SeedEmbeddingAsync(db, offers[i], EmbedModel, CanonicalHash(offers[i]), Unit(i));
        }

        for (var i = 3; i < 5; i++)
        {
            await SeedEmbeddingAsync(db, offers[i], "other/model", CanonicalHash(offers[i]), Unit(i));
        }

        for (var i = 5; i < 7; i++)
        {
            await SeedEmbeddingAsync(db, offers[i], EmbedModel, new string('f', 64), Unit(i));
        }

        var embeddings = PrefilterEmbeddings(profile, offers);
        await using var services = BuildServices(db, profile, RankingForAll(offers), prefilterTopN: 3, embeddings: embeddings);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            Assert.Empty(embeddings.InputsFor(offers[i].Marker));
        }

        for (var i = 3; i < 10; i++)
        {
            Assert.Single(embeddings.InputsFor(offers[i].Marker));
        }

        Assert.All(embeddings.Calls.Where(c => !c.ProfileData), c => Assert.All(c.Inputs, i => Assert.DoesNotContain(profile.PrefSentinel, i, StringComparison.Ordinal)));
        // Each offer-embedding call is identified by its own offer's marker and must be unmarked; the profile call
        // is identified independently by the profile sentinel and must be marked.
        for (var i = 3; i < 10; i++)
        {
            var offerCall = Assert.Single(embeddings.Calls, c => c.Inputs.Any(input => input.Contains(offers[i].Marker, StringComparison.Ordinal)));
            Assert.False(offerCall.ProfileData);
        }

        var profileCall = Assert.Single(embeddings.Calls, c => c.Inputs.Any(input => input.Contains(profile.PrefSentinel, StringComparison.Ordinal)));
        Assert.True(profileCall.ProfileData);
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.OfferEmbeddings.AsNoTracking().ToDictionaryAsync(e => e.OfferId);
        Assert.Equal(10, rows.Count);
        foreach (var offer in offers)
        {
            Assert.Equal((EmbedModel, CanonicalHash(offer)), (rows[offer.OfferId].Model, rows[offer.OfferId].TextHash));
        }
    }

    // ---- M1-T3 AC7: off, or not exceeded, changes nothing ------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(10)]
    [Trait("Category", "Integration")]
    public async Task WithThePrefilterOffOrNotExceededEveryDueOfferIsRankedWithoutEmbeddingOrCutRows(int? topN)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var fake = RankingForAll(offers);
        var embeddings = topN is null ? null : new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions);
        await using var services = BuildServices(db, profile, fake, prefilterTopN: topN, embeddings: embeddings);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal(10, fake.Calls.Count);
        Assert.Equal((10, 0), (summary.Scored, summary.Prefiltered));
        Assert.Empty(embeddings?.Calls ?? []);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.Status == ScoreStatus.Cut));
        Assert.False(await context.ProfileEmbeddings.AnyAsync());
    }

    // ---- M1-T3 AC18: the kept candidates are ordered by cosine distance in SQL ---------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheKeptCandidatesAreSelectedByAPgvectorCosineDistanceOrderByInSql()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var recorder = new CommandTextRecorder();
        // The nearest three are non-consecutive ids, so the assertion below also proves the query's result is used.
        var nearest = new[] { offers[1], offers[4], offers[9] };
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .On(offers[1].Marker, Unit(0))
            .On(offers[4].Marker, Near(1f))
            .On(offers[9].Marker, Near(2f));
        var axis = 2;
        foreach (var offer in offers.Except(nearest))
        {
            embeddings.On(offer.Marker, Unit(axis++));
        }

        await using var services = BuildServices(db, profile, RankingForAll(offers), prefilterTopN: 3, embeddings: embeddings, interceptor: recorder);

        await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Contains(recorder.Commands, c => c.Contains("<=>", StringComparison.Ordinal) && c.Contains("ORDER BY", StringComparison.Ordinal));
        await using var context = PostgresContainerFixture.NewContext(db);
        var succeededIds = await context.OfferScores.Where(s => s.Status == ScoreStatus.Succeeded).Select(s => s.OfferId).OrderBy(id => id).ToListAsync();
        Assert.Equal(nearest.Select(o => o.OfferId).OrderBy(id => id).ToList(), succeededIds);
    }

    // ---- M1-T3 AC10: spans and logs stay content-free with the prefilter on -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithThePrefilterOnNoSpanOrLogHoldsProfileOrOfferCanaryTextAndTheSummaryLogsPrefiltered()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var profile = WriteProfile($"Teams of five to nine engineers {canary.Value}");
        var kept = await SeedReadyAsync(db, "kept");
        var cut = await SeedReadyAsync(db, "cut");
        var fake = new ScriptedChatClient()
            .On(kept.Marker, ScriptedAnswer.Reply(Answer(70, "Fits.")))
            .On(cut.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .On(kept.Marker, Unit(0))
            .On(cut.Marker, Unit(1));
        var logs = new CollectingLoggerProvider();
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == JobRadarActivitySources.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var services = BuildServices(db, profile, fake, logs: logs, prefilterTopN: 1, embeddings: embeddings);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((1, 1), (summary.Scored, summary.Prefiltered));
        var forbidden = profile.NonBlankLines.Concat([canary.Value, kept.Marker, cut.Marker]).ToList();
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

        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.State.Any(p => p.Key == "Prefiltered"));
        Assert.Equal(1, info.State.Single(p => p.Key == "Prefiltered").Value);
    }

    // ---- M1-T3 AC11: a closed guard stops the prefilter run before any access -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedAndThePrefilterOnADirectRunThrowsTheLockAndTouchesNoModelOrDatabase()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var fake = RankingForAll(offers);
        var embeddings = PrefilterEmbeddings(profile, offers);
        var commands = new CountingCommandInterceptor();
        await using var services = BuildServices(db, profile, fake, open: false, interceptor: commands, prefilterTopN: 3, embeddings: embeddings);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Equal(0, commands.Count);
        Assert.Empty(embeddings.Calls);
        Assert.Empty(fake.Calls);
    }

    // ---- M1-T3 AC12: the guard closes inside the offer embedding call -------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AGuardThatClosesInsideTheOfferEmbeddingCallStopsTheRunBeforeAnyProfileEmbeddingAccess()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = await SeedTenAsync(db);
        var fake = RankingForAll(offers);
        var railway = FixedEnvironmentVariables.Staging();
        var embeddings = PrefilterEmbeddings(profile, offers)
            .BeforeCall(1, _ =>
            {
                railway.Set(PrivateDataGuard.EnvironmentNameVariable, "production");
                return Task.CompletedTask;
            });
        var recorder = new CommandTextRecorder();
        await using var services = BuildServices(db, profile, fake, railway: railway, prefilterTopN: 3, embeddings: embeddings, interceptor: recorder);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.DoesNotContain(recorder.Commands, c => c.Contains("profile_embeddings", StringComparison.Ordinal));
        Assert.Empty(embeddings.InputsFor(profile.PrefSentinel));
        Assert.Empty(fake.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.Status == ScoreStatus.Cut));
        Assert.False(await context.ProfileEmbeddings.AnyAsync());
    }

    // ---- M1-T3 AC13: the guard closes inside the profile embedding call -----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AGuardThatClosesInsideTheProfileEmbeddingCallWritesNoProfileEmbeddingRowAndNoCutRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = new List<Seeded> { await SeedReadyAsync(db, "a"), await SeedReadyAsync(db, "b"), await SeedReadyAsync(db, "c") };
        foreach (var offer in offers)
        {
            await SeedEmbeddingAsync(db, offer, EmbedModel, CanonicalHash(offer), Unit(0));
        }

        var fake = RankingForAll(offers);
        var railway = FixedEnvironmentVariables.Staging();
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .BeforeCall(1, _ =>
            {
                railway.Set(PrivateDataGuard.EnvironmentNameVariable, "production");
                return Task.CompletedTask;
            });
        var recorder = new CommandTextRecorder();
        await using var services = BuildServices(db, profile, fake, railway: railway, prefilterTopN: 1, embeddings: embeddings, interceptor: recorder);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Single(embeddings.InputsFor(profile.PrefSentinel));
        Assert.DoesNotContain(recorder.Commands, c => c.Contains("INSERT INTO profile_embeddings", StringComparison.Ordinal) || c.Contains("UPDATE profile_embeddings", StringComparison.Ordinal));
        Assert.Empty(fake.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.ProfileEmbeddings.AnyAsync(p => p.ProfileVersion == profile.Version));
        Assert.False(await context.OfferScores.AnyAsync(s => s.Status == ScoreStatus.Cut));
    }

    // ---- M1-T3 AC14: an oversized profile skips the prefilter, fail-soft ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOversizedProfileIsNeverEmbeddedAndTheRunRanksEveryOfferWithAContentFreeReasonCode()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile(new string('ż', 300));
        var offers = new List<Seeded> { await SeedReadyAsync(db, "a"), await SeedReadyAsync(db, "b"), await SeedReadyAsync(db, "c") };
        var fake = RankingForAll(offers);
        var embeddings = PrefilterEmbeddings(profile, offers);
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(db, profile, fake, logs: logs, prefilterTopN: 1, embeddings: embeddings,
            extraSettings: new Dictionary<string, string?> { ["Llm:Limits:Embeddings:MaxInputTokens"] = "512" });

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((3, 0), (summary.Scored, summary.Prefiltered));
        Assert.Equal(3, fake.Calls.Count);
        Assert.Empty(embeddings.InputsFor(profile.PrefSentinel));
        var reason = Assert.Single(logs.Entries, e => e.State.Any(p => p.Key == "Reason" && Equals(p.Value, "profile_too_large")));
        Assert.DoesNotContain(profile.Preference, string.Join('\n', reason.AllText()), StringComparison.Ordinal);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.Status == ScoreStatus.Cut));
        Assert.False(await context.ProfileEmbeddings.AnyAsync());
    }

    // ---- M1-T3 AC15: a failed embedding call skips the prefilter, never retried ---------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedPrefilterEmbeddingCallIsNotRetriedAndTheRunRanksEveryOfferWithoutCutRows()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        var offers = new List<Seeded> { await SeedReadyAsync(db, "a"), await SeedReadyAsync(db, "b"), await SeedReadyAsync(db, "c") };
        var fake = RankingForAll(offers);
        var embeddings = PrefilterEmbeddings(profile, offers)
            .ThrowOnCall(1, new LlmRequestFailedException(502, "error status"));
        await using var services = BuildServices(db, profile, fake, prefilterTopN: 1, embeddings: embeddings);

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((3, 0), (summary.Scored, summary.Prefiltered));
        Assert.Equal(3, fake.Calls.Count);
        Assert.Single(embeddings.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.False(await context.OfferScores.AnyAsync(s => s.Status == ScoreStatus.Cut));
    }

    // ---- M1-T3 review: a stale vector on an oversized offer cannot take a slot ---------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AOversizedOfferWithAStaleCloseVectorCannotDisplaceAComparableOfferFromTheKeptSlots()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var profile = WriteProfile();
        // The oversized offer's current canonical text is over the embedding limit, but it keeps an old, very close
        // vector for the pinned model. The comparable offer's fresh vector is a little farther from the profile.
        var staleBig = await SeedReadyAsync(db, "stale-big", filler: new string('x', 800));
        var comparable = await SeedReadyAsync(db, "comparable");
        var far = await SeedReadyAsync(db, "far");
        await SeedEmbeddingAsync(db, staleBig, EmbedModel, new string('f', 64), Unit(0));
        var offers = new List<Seeded> { staleBig, comparable, far };
        var fake = RankingForAll(offers);
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .On(comparable.Marker, Near(1f))
            .On(far.Marker, Unit(5));
        await using var services = BuildServices(db, profile, fake, prefilterTopN: 1, embeddings: embeddings,
            extraSettings: new Dictionary<string, string?> { ["Llm:Limits:Embeddings:MaxInputTokens"] = "512" });

        var summary = await services.GetRequiredService<IRankingJob>().RunAsync(profile.Snapshot, CancellationToken.None);

        Assert.Equal((1, 2), (summary.Scored, summary.Prefiltered));
        Assert.Single(fake.CallsFor(comparable.Marker));
        Assert.Empty(fake.CallsFor(staleBig.Marker));
        Assert.Empty(fake.CallsFor(far.Marker));
        // The oversized offer is never embedded, and its stale vector does not take the slot.
        Assert.Empty(embeddings.InputsFor(staleBig.Marker));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(ScoreStatus.Succeeded, (await context.OfferScores.SingleAsync(s => s.OfferId == comparable.OfferId)).Status);
        Assert.Equal(ScoreStatus.Cut, (await context.OfferScores.SingleAsync(s => s.OfferId == staleBig.OfferId)).Status);
        Assert.Equal(ScoreStatus.Cut, (await context.OfferScores.SingleAsync(s => s.OfferId == far.OfferId)).Status);
    }

    // ---- M1-T3 review: a cached profile vector cannot bypass the embedding limit -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACachedProfileVectorOverALoweredEmbeddingLimitSkipsThePrefilterAndRanksEveryOffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var prefSentinel = $"pref-sentinel-{Guid.NewGuid():N}";
        var preferences = $"Teams of five to nine engineers {prefSentinel} " + new string('ż', 300);
        OwnerProfile row;
        await using (var seed = PostgresContainerFixture.NewContext(db))
        {
            row = OwnerProfile.Create(preferences, DateTimeOffset.UtcNow);
            seed.OwnerProfiles.Add(row);
            await seed.SaveChangesAsync();
        }

        var snapshot = ProfileSnapshot.FromDatabase(row);
        var first = new List<Seeded> { await SeedReadyAsync(db, "a"), await SeedReadyAsync(db, "b"), await SeedReadyAsync(db, "c") };
        var firstEmbeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(prefSentinel, Unit(0))
            .On(first[0].Marker, Unit(0))
            .On(first[1].Marker, Near(1f))
            .On(first[2].Marker, Unit(5));
        await using (var services = BuildServices(db, WriteProfile(), RankingForAll(first), prefilterTopN: 1, embeddings: firstEmbeddings))
        {
            await services.GetRequiredService<IRankingJob>().RunAsync(snapshot, CancellationToken.None);
        }

        // The profile vector is now cached for this version.
        Assert.Single(firstEmbeddings.InputsFor(prefSentinel));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.True(await context.ProfileEmbeddings.AnyAsync(p => p.ProfileVersion == snapshot.Version));
        }

        // A later run lowers the embedding limit below the persisted profile's byte length and has new due offers.
        var fresh = new List<Seeded> { await SeedReadyAsync(db, "d"), await SeedReadyAsync(db, "e"), await SeedReadyAsync(db, "f") };
        var fake = RankingForAll(fresh);
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(prefSentinel, Unit(0))
            .On(fresh[0].Marker, Unit(0))
            .On(fresh[1].Marker, Near(1f))
            .On(fresh[2].Marker, Unit(5));
        var logs = new CollectingLoggerProvider();
        await using var run = BuildServices(db, WriteProfile(), fake, logs: logs, prefilterTopN: 1, embeddings: embeddings,
            extraSettings: new Dictionary<string, string?> { ["Llm:Limits:Embeddings:MaxInputTokens"] = "512" });

        var summary = await run.GetRequiredService<IRankingJob>().RunAsync(snapshot, CancellationToken.None);

        Assert.Equal((3, 0), (summary.Scored, summary.Prefiltered));
        Assert.Equal(3, fake.Calls.Count);
        Assert.Empty(embeddings.InputsFor(prefSentinel));
        var reason = Assert.Single(logs.Entries, e => e.State.Any(p => p.Key == "Reason" && Equals(p.Value, "profile_too_large")));
        Assert.DoesNotContain(preferences, string.Join('\n', reason.AllText()), StringComparison.Ordinal);
        await using var after = PostgresContainerFixture.NewContext(db);
        // Only the two Cut rows from the first run exist; the cached profile row is untouched.
        Assert.Equal(2, await after.OfferScores.CountAsync(s => s.Status == ScoreStatus.Cut));
        Assert.Equal(1, await after.ProfileEmbeddings.CountAsync(p => p.ProfileVersion == snapshot.Version));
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

    /// <summary>
    /// Turns the deployment into production right after the first offer_scores write. Npgsql runs INSERT … RETURNING
    /// as a reader, so the write is seen in <see cref="ReaderExecutedAsync"/>, not as a non-query.
    /// </summary>
    private sealed class CloseGuardAfterFirstScoreWrite(FixedEnvironmentVariables railway) : DbCommandInterceptor
    {
        private int _writes;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO offer_scores", StringComparison.Ordinal) && Interlocked.Increment(ref _writes) == 1)
            {
                railway.Set(PrivateDataGuard.EnvironmentNameVariable, "production");
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A one-hot vector at the search column's dimension.</summary>
    private static float[] Unit(int axis)
    {
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[axis] = 1f;
        return vector;
    }

    /// <summary>A vector [1, second, 0, …]: cosine distance 1 - 1/sqrt(1 + second²) from Unit(0), growing with second.</summary>
    private static float[] Near(float second)
    {
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[0] = 1f;
        vector[1] = second;
        return vector;
    }

    private static async Task<List<Seeded>> SeedTenAsync(string connectionString)
    {
        var offers = new List<Seeded>();
        foreach (var label in new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i", "j" })
        {
            offers.Add(await SeedReadyAsync(connectionString, label));
        }

        return offers;
    }

    private static ScriptedChatClient RankingForAll(List<Seeded> offers)
    {
        var fake = new ScriptedChatClient();
        foreach (var offer in offers)
        {
            fake.On(offer.Marker, ScriptedAnswer.Reply(Answer(60, "Fits.")));
        }

        return fake;
    }

    /// <summary>Embeddings at known cosine distances from the profile: offers 0, 1, 2 nearest, the rest at distance 1.</summary>
    private static ScriptedEmbeddingGenerator PrefilterEmbeddings(TestProfile profile, List<Seeded> offers)
    {
        var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions)
            .On(profile.PrefSentinel, Unit(0))
            .On(offers[0].Marker, Unit(0))
            .On(offers[1].Marker, Near(1f))
            .On(offers[2].Marker, Near(2f));
        for (var i = 3; i < offers.Count; i++)
        {
            embeddings.On(offers[i].Marker, Unit(i - 2));
        }

        return embeddings;
    }

    /// <summary>The hash of the offer's canonical deduplication text, as the prefilter and deduplication compute it.</summary>
    private static string CanonicalHash(Seeded offer) =>
        Hash(DeduplicationJob.CanonicalText(offer.Title, "Acme Synthetic", ["C#"], offer.Payload));

    private static async Task SeedEmbeddingAsync(string connectionString, Seeded offer, string model, string textHash, float[] vector)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferEmbeddings.Add(new OfferEmbedding(offer.OfferId, model, textHash, vector, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    /// <summary>Records only the text of every database command (never parameter values).</summary>
    private sealed class CommandTextRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyList<string> Commands => _commands.ToArray();

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            _commands.Enqueue(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            _commands.Enqueue(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            _commands.Enqueue(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed record TestProfile(string Path, string Version, string CvSummary, string MustHave, string Preference, string CvSentinel, string MustSentinel, string PrefSentinel, IReadOnlyList<string> NonBlankLines, ProfileSnapshot Snapshot);

    private sealed record Seeded(long OfferId, long RawOfferId, string ExternalId, string Marker, string Title, string Payload, string ContentHash);

    /// <summary>Writes a fictional profile with unique sentinels to a new temp file; the version is the SHA-256 of its bytes.</summary>
    private TestProfile WriteProfile(string? preferenceOverride = null)
    {
        var cvSentinel = $"cv-sentinel-{Guid.NewGuid():N}";
        var mustSentinel = $"must-sentinel-{Guid.NewGuid():N}";
        var prefSentinel = $"pref-sentinel-{Guid.NewGuid():N}";
        var cvSummary = $"Ottoline Brackwater (fictional) restores tide clocks for an imaginary harbour. {cvSentinel}";
        var mustHave = $"Ranking work on large text collections {mustSentinel}";
        var preference = preferenceOverride ?? $"Teams of five to nine engineers {prefSentinel}";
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
        DbCommandInterceptor? interceptor = null,
        FixedEnvironmentVariables? railway = null,
        IChatClient? screening = null,
        bool? cascade = null,
        RecordingHttpHandler? langfuse = null,
        Dictionary<string, string?>? extraSettings = null,
        int? prefilterTopN = null,
        ScriptedEmbeddingGenerator? embeddings = null)
    {
        var services = BaseServices(connectionString, maxAttempts, logs, out _, open, interceptor, railway, cascade, extraSettings, prefilterTopN, embeddings);
        services.AddKeyedSingleton(LlmSteps.Ranking, ranking);
        if (screening is not null)
        {
            services.AddKeyedSingleton(LlmSteps.Screening, screening);
        }

        if (langfuse is not null)
        {
            services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => langfuse);
        }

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
        DbCommandInterceptor? interceptor = null,
        FixedEnvironmentVariables? railway = null,
        bool? cascade = null,
        Dictionary<string, string?>? extraSettings = null,
        int? prefilterTopN = null,
        ScriptedEmbeddingGenerator? embeddings = null)
    {
        settings = PrivateDataTestSettings.Open();
        if (maxAttempts is { } attempts)
        {
            settings["Ranking:MaxAttempts"] = attempts.ToString(CultureInfo.InvariantCulture);
        }

        if (cascade is { } enabled)
        {
            settings["Ranking:Cascade:Enabled"] = enabled ? "true" : "false";
        }

        if (prefilterTopN is { } topN)
        {
            settings["Ranking:PrefilterTopN"] = topN.ToString(CultureInfo.InvariantCulture);
            settings["Llm:Embeddings:Model"] = EmbedModel;
        }

        foreach (var (key, value) in extraSettings ?? [])
        {
            settings[key] = value;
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
        if (prefilterTopN is not null)
        {
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings ?? new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions));
            services.AddSingleton(LlmOptions.FromConfiguration(configuration));
        }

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
        bool setGroup = true,
        string filler = "",
        string source = Source,
        SalaryRange[]? salaries = null)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var marker = $"marker-{Guid.NewGuid():N}";
        var payload = Payload(externalId, marker, filler);
        var hash = Hash(payload);
        var title = $"Synthetic Engineer {label}";
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(source, externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        var offer = new Offer(title, $"https://example.test/offers/{externalId}", raw.Id)
        {
            Company = "Acme Synthetic",
            Seniority = "senior",
            WorkMode = "remote",
            ContractTypes = ["B2B"],
            RequiredSkills = requiredSkills ?? ["C#"],
            SalaryRanges = salaries ?? (salary is null ? [] : [salary]),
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

    private static string Payload(string externalId, string marker, string filler = "") =>
        $$"""{ "externalId": "{{externalId}}", "content": "Made-up offer for tests {{marker}}.{{filler}}" }""";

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

    /// <summary>Langfuse keys and a prompt base URL the fake "Langfuse" handler answers for.</summary>
    private static Dictionary<string, string?> LangfuseSettings(SyntheticLangfuseKeys keys) => new()
    {
        ["Telemetry:Langfuse:PublicKey"] = keys.PublicValue,
        ["Telemetry:Langfuse:SecretKey"] = keys.SecretValue,
        ["Prompts:BaseUrl"] = "https://langfuse.example.test",
    };

    private static string EmbeddedPrompt()
    {
        using var stream = typeof(RankingJob).Assembly.GetManifestResourceStream("JobRadar.Core.Ranking.Prompts.ranking.md");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string EmbeddedScreeningPrompt()
    {
        using var stream = typeof(RankingJob).Assembly.GetManifestResourceStream("JobRadar.Core.Ranking.Prompts.screening.md");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task SetLanguageAsync(string connectionString, AppLanguage language)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await new AppSettingsStore(context).SetLanguageAsync(language, CancellationToken.None);
    }

    /// <summary>Composes a digest from the stored scores, as the daily pipeline does after ranking.</summary>
    private static async Task ComposeDigestAsync(string connectionString, TestProfile profile)
    {
        var settings = PrivateDataTestSettings.Open();
        settings["Digest:LinkSigningKey"] = string.Concat(Enumerable.Repeat("synthetic-digest-signing-", 2)) + Guid.NewGuid().ToString("N");
        settings["Digest:FeedbackBaseUrl"] = "https://feedback.example.test/digest/feedback";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        services.AddJobRadarDigest(configuration);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.GetRequiredService<IDigestComposer>().ComposeAsync(profile.Snapshot, CancellationToken.None);
    }

    /// <summary>Every column of every digest_items row, with its row version (<c>xmin</c>) so a rewrite shows.</summary>
    private static async Task<List<string>> DigestItemRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT i.xmin::text || ' ' || to_jsonb(i)::text FROM digest_items i ORDER BY id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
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
