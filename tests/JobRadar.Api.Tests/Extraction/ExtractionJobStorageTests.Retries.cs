using JobRadar.Api.Tests.Support;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Api.Tests.Extraction;

/// <summary>#423: offers stored Failed with answer_empty or answer_truncated are extracted again a bounded number of times.</summary>
public sealed partial class ExtractionJobStorageTests
{
    // ---- #423 AC1, AC2: a stored empty or truncated failure is extracted by the next run -------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("answer_truncated")]
    [InlineData("answer_empty")]
    public async Task AnOfferStoredFailedWithAnEmptyOrTruncatedAnswerIsExtractedByTheNextRun(string reason)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "retry");
        await SeedFailedOutcomeAsync(db, offer, reason, attempts: 2);
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Retried").ToJsonString()));
        await using var services = BuildServices(db, fake);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Single(fake.CallsFor(offer.Marker));
        Assert.Equal((1, 1, 0, 0), (summary.Processed, summary.Succeeded, summary.Failed, summary.Skipped));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal("Retried", (await context.Offers.SingleAsync(o => o.RawOfferId == offer.Id)).Title);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        Assert.Equal((ExtractionStatus.Succeeded, offer.ContentHash, (string?)null), (outcome.Status, outcome.ContentHash, outcome.FailureReason));
    }

    // ---- #423 AC3: with the default of one retry, an offer that keeps answering empty is retried once ----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferThatKeepsAnsweringEmptyIsRetriedOnceThenSkippedByEveryLaterRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "empty");
        await SeedFailedOutcomeAsync(db, offer, "answer_empty", attempts: 1);
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(string.Empty));
        await using var services = BuildServices(db, fake, maxAttempts: 1,
            extraSettings: new() { ["Extraction:MaxEmptyAnswerRetries"] = "1" });
        var job = services.GetRequiredService<IExtractionJob>();

        var first = await job.RunAsync(CancellationToken.None);

        Assert.Single(fake.CallsFor(offer.Marker));
        Assert.Equal((1, 1, 0), (first.Processed, first.Failed, first.Skipped));
        Assert.Equal((ExtractionStatus.Failed, "answer_empty", 1), await OutcomeOfAsync(db, offer));

        foreach (var _ in Enumerable.Range(0, 2))
        {
            var later = await job.RunAsync(CancellationToken.None);

            Assert.Single(fake.CallsFor(offer.Marker));
            Assert.Equal((0, 1), (later.Processed, later.Skipped));
            Assert.Equal((ExtractionStatus.Failed, "answer_empty", 1), await OutcomeOfAsync(db, offer));
        }
    }

    // ---- #423 AC4: a bound of two retries re-extracts the offer in exactly the next two runs -------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTwoRetriesATruncatedOfferIsReExtractedInTheNextTwoRunsThenSkipped()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "truncated");
        await SeedFailedOutcomeAsync(db, offer, "answer_truncated", attempts: 1);
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Finished(string.Empty, ChatFinishReason.Length, 2048));
        await using var services = BuildServices(db, fake, maxAttempts: 1,
            extraSettings: new() { ["Extraction:MaxEmptyAnswerRetries"] = "2" });
        var job = services.GetRequiredService<IExtractionJob>();

        await job.RunAsync(CancellationToken.None);
        Assert.Single(fake.CallsFor(offer.Marker));
        Assert.Equal((ExtractionStatus.Failed, "answer_truncated", 1), await OutcomeOfAsync(db, offer));

        await job.RunAsync(CancellationToken.None);
        Assert.Equal(2, fake.CallsFor(offer.Marker).Count);
        Assert.Equal((ExtractionStatus.Failed, "answer_truncated", 2), await OutcomeOfAsync(db, offer));

        var third = await job.RunAsync(CancellationToken.None);
        var fourth = await job.RunAsync(CancellationToken.None);

        Assert.Equal(2, fake.CallsFor(offer.Marker).Count);
        Assert.Equal((0, 1, 0, 1), (third.Processed, third.Skipped, fourth.Processed, fourth.Skipped));
        Assert.Equal((ExtractionStatus.Failed, "answer_truncated", 2), await OutcomeOfAsync(db, offer));
    }

    // ---- #423 AC5: other failure codes are never retried -------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersFailedWithCriteriaInputTooLargeOrAValidationCodeAreNotRetried()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var dropped = await SeedAsync(db, "dropped");
        var big = await SeedAsync(db, "big");
        var notJson = await SeedAsync(db, "not-json");
        await SeedFailedOutcomeAsync(db, dropped, OfferExtraction.CriteriaFailedReason, attempts: 0);
        await SeedFailedOutcomeAsync(db, big, LlmInputTooLargeException.ReasonCode, attempts: 1);
        await SeedFailedOutcomeAsync(db, notJson, "answer_not_json", attempts: 2);
        var before = await SnapshotAsync(db);
        var fake = new ScriptedChatClient();
        var judge = new FakeCriteriaJudge();
        await using var services = BuildServices(db, fake, judge: judge);

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Empty(judge.Calls);
        Assert.Equal((0, 3), (summary.Processed, summary.Skipped));
        Assert.Equal(before, await SnapshotAsync(db));
    }

    // ---- #423 AC6: new content starts the retry count again -----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferOutOfRetriesIsExtractedAgainWhenItsContentChangesAndGetsItsRetryBack()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "spent");
        await SeedFailedOutcomeAsync(db, offer, "answer_empty", attempts: 1, retries: 1);
        var updated = await ReingestAsync(db, offer, "new content");
        var fake = new ScriptedChatClient().On(updated.Marker, ScriptedAnswer.Reply(string.Empty));
        await using var services = BuildServices(db, fake, maxAttempts: 1);
        var job = services.GetRequiredService<IExtractionJob>();

        await job.RunAsync(CancellationToken.None);

        Assert.Single(fake.CallsFor(updated.Marker));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
            Assert.Equal((updated.ContentHash, ExtractionStatus.Failed, "answer_empty", 0),
                (outcome.ContentHash, outcome.Status, outcome.FailureReason, outcome.EmptyAnswerRetries));
        }

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(2, fake.CallsFor(updated.Marker).Count);
        Assert.Equal((ExtractionStatus.Failed, "answer_empty", 1), await OutcomeOfAsync(db, offer));
    }

    // ---- #423 AC7: a deferred retry keeps its stored row and count ---------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARetryDeferredByARequestFailureKeepsItsRowAndIsTriedAgainOnTheNextRun()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "flaky");
        await SeedFailedOutcomeAsync(db, offer, "answer_empty", attempts: 1);
        var before = await SnapshotAsync(db);
        var failing = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Throw(new LlmRequestFailedException(null, "HttpRequestException")));
        await using (var first = BuildServices(db, failing))
        {
            var summary = await first.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

            Assert.Equal((0, 1, 0), (summary.Processed, summary.Deferred, summary.Skipped));
        }

        Assert.Equal(before, await SnapshotAsync(db));
        var fake = new ScriptedChatClient().On(offer.Marker, ScriptedAnswer.Reply(Answer(offer, "Flaky").ToJsonString()));
        await using var services = BuildServices(db, fake);

        var second = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(1, second.Succeeded);
        Assert.Equal(ExtractionStatus.Succeeded, (await OutcomeOfAsync(db, offer)).Status);
    }

    // ---- #423 AC8: a run-now retries only its own source's offers -----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowRetriesOnlyItsOwnSourcesFailedOffersAndAFullRunRetriesTheRest()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedAsync(db, "a", source: "source-a");
        var b = await SeedAsync(db, "b", source: "source-b");
        await SeedFailedOutcomeAsync(db, a, "answer_truncated", attempts: 1);
        await SeedFailedOutcomeAsync(db, b, "answer_truncated", attempts: 1);
        var fake = new ScriptedChatClient()
            .On(a.Marker, ScriptedAnswer.Reply(Answer(a, "A").ToJsonString()))
            .On(b.Marker, ScriptedAnswer.Reply(Answer(b, "B").ToJsonString()));
        await using var services = BuildServices(db, fake);
        var job = services.GetRequiredService<IExtractionJob>();

        await job.RunAsync("source-a", CancellationToken.None);

        Assert.Single(fake.CallsFor(a.Marker));
        Assert.Empty(fake.CallsFor(b.Marker));
        Assert.Equal(ExtractionStatus.Succeeded, (await OutcomeOfAsync(db, a)).Status);
        Assert.Equal((ExtractionStatus.Failed, "answer_truncated", 0), await OutcomeOfAsync(db, b));

        await job.RunAsync(CancellationToken.None);

        Assert.Single(fake.CallsFor(a.Marker));
        Assert.Single(fake.CallsFor(b.Marker));
        Assert.Equal(ExtractionStatus.Succeeded, (await OutcomeOfAsync(db, b)).Status);
    }

    // ---- #423 AC9: zero turns retries off ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithZeroRetriesAnOfferStoredFailedWithAnEmptyAnswerIsNotRetried()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedAsync(db, "off");
        await SeedFailedOutcomeAsync(db, offer, "answer_empty", attempts: 1);
        var fake = new ScriptedChatClient();
        await using var services = BuildServices(db, fake, extraSettings: new() { ["Extraction:MaxEmptyAnswerRetries"] = "0" });

        var summary = await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(fake.Calls);
        Assert.Equal((0, 1), (summary.Processed, summary.Skipped));
    }

    /// <summary>Stores a Failed outcome of <paramref name="offer"/>'s current content, as an earlier run would have.</summary>
    private static async Task SeedFailedOutcomeAsync(string connectionString, Seeded offer, string reason, int attempts, int retries = 0)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.OfferExtractions.Add(new OfferExtraction(offer.Id, offer.ContentHash, ExtractionStatus.Failed, attempts, reason, null, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE offer_extractions SET empty_answer_retries = {retries} WHERE raw_offer_id = {offer.Id}");
    }

    private static async Task<(ExtractionStatus Status, string? Reason, int Retries)> OutcomeOfAsync(string connectionString, Seeded offer)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var outcome = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == offer.Id);
        return (outcome.Status, outcome.FailureReason, outcome.EmptyAnswerRetries);
    }
}
