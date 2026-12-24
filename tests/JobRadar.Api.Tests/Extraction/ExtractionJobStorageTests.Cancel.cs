using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Api.Tests.Extraction;

/// <summary>#431: an answer the model already returned is saved even when the run is cancelled right after it.</summary>
public sealed partial class ExtractionJobStorageTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnExtractionAnswerReturnedAfterTheRunWasCancelledIsSavedAndNoLaterCallStarts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await SeedAsync(db, "cancel-first");
        var second = await SeedAsync(db, "cancel-second");
        using var run = new CancellationTokenSource();
        var model = new ScriptedChatClient()
            .On(first.Marker, ScriptedAnswer.Reply(Answer(first, "Engineer one").ToJsonString(), 0.002))
            .On(second.Marker, ScriptedAnswer.Reply(Answer(second, "Engineer two").ToJsonString()));
        await using var services = BuildServices(db, new CancelOnCallClient(model, run), extraSettings: Parallel(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services.GetRequiredService<IExtractionJob>().RunAsync(run.Token));

        Assert.Single(model.Calls);
        Assert.Empty(model.CallsFor(second.Marker));
        await using var context = PostgresContainerFixture.NewContext(db);
        var extraction = await context.OfferExtractions.AsNoTracking().SingleAsync();
        Assert.Equal((first.Id, first.ContentHash, ExtractionStatus.Succeeded, 0.002m), (extraction.RawOfferId, extraction.ContentHash, extraction.Status, extraction.CostUsd));
        var offer = await context.Offers.AsNoTracking().SingleAsync();
        Assert.Equal((first.Id, "Engineer one"), (offer.RawOfferId, offer.Title));

        // The next run calls the model only for the offer that was not done.
        var next = new ScriptedChatClient()
            .On(first.Marker, ScriptedAnswer.Reply(Answer(first, "Engineer one").ToJsonString()))
            .On(second.Marker, ScriptedAnswer.Reply(Answer(second, "Engineer two").ToJsonString()));
        await using var nextServices = BuildServices(db, next, extraSettings: Parallel(1));
        var summary = await nextServices.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        Assert.Empty(next.CallsFor(first.Marker));
        Assert.Single(next.CallsFor(second.Marker));
        Assert.Equal((1, 1), (summary.Succeeded, summary.Skipped));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACriteriaJudgmentReturnedAfterTheRunWasCancelledIsSavedAndNoLaterCallStarts(bool drops)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var key = await SeedSourceAsync(db, B2BCriteria());
        var first = await SeedAsync(db, "judged-first", source: key);
        var second = await SeedAsync(db, "judged-second", source: key);
        using var run = new CancellationTokenSource();
        var judge = new FakeCriteriaJudge()
            .On(first.Marker, _ =>
            {
                run.Cancel();
                return drops ? new CriteriaJudgment([Fails("c1", 0.97), Meets("c2", 0.9)], 0.001m, null) : MeetsBoth();
            })
            .On(second.Marker, _ => MeetsBoth());
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}"));
        await using var services = BuildServices(db, model, judge: judge, extraSettings: Parallel(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services.GetRequiredService<IExtractionJob>().RunAsync(run.Token));

        Assert.Empty(model.Calls);
        Assert.Single(judge.Calls);
        var check = await CheckOfAsync(db, first.Id);
        Assert.NotNull(check);
        Assert.Equal(first.ContentHash, check.ContentHash);
        Assert.Equal(drops ? CriteriaCheckOutcome.Dropped : CriteriaCheckOutcome.Checked, check.Outcome);
        Assert.Null(await CheckOfAsync(db, second.Id));
        await using var context = PostgresContainerFixture.NewContext(db);
        var extractions = await context.OfferExtractions.AsNoTracking().ToListAsync();
        if (drops)
        {
            var dropped = Assert.Single(extractions);
            Assert.Equal((first.Id, ExtractionStatus.Failed, OfferExtraction.CriteriaFailedReason), (dropped.RawOfferId, dropped.Status, dropped.FailureReason));
        }
        else
        {
            Assert.Empty(extractions);
        }
    }

    /// <summary>Cancels the run's token during every call, then returns the inner client's answer; it ignores the token.</summary>
    private sealed class CancelOnCallClient(IChatClient inner, CancellationTokenSource run) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await inner.GetResponseAsync(messages, options, CancellationToken.None);
            await run.CancelAsync();
            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The cancelling chat client does not stream.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
