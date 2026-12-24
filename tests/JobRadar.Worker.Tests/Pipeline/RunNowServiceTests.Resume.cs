using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using JobRadar.Worker.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>#431: a run-now that times out keeps what it finished, and the next run-now only does the rest.</summary>
public sealed partial class RunNowServiceTests
{
    private const string ResumeBoardPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowThatTimesOutDuringTheThirdExtractionKeepsTheFinishedOffersAndTheNextRunNowExtractsOnlyTheRest()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var ids = new[] { "r01", "r02", "r03", "r04", "r05" };
        var board = new FakeBoard(OfferSource.BoardKind, _ => ids.Select(Item));
        var time = new PollClock(Start);
        var judge = new CountingJudge();
        var extraction = new ResumeExtractionClient(ids);
        // The fake clock passes the run-now timeout while the third extraction call is in flight; that call still returns.
        extraction.During(3, () => time.Advance(TimeSpan.FromMinutes(5)));
        OfferSource a;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Contract, "A B2B contract")]).ToJson();
            a = await new OfferSourceStore(context).AddAsync("Board A", OfferSource.BoardKind, "https://a.example.test/", null, criteria, ResumeBoardPlan, true, CancellationToken.None);
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        var settings = new Dictionary<string, string?> { ["Pipeline:RunNow:Timeout"] = "00:05:00", ["Extraction:MaxParallel"] = "1" };
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], extraction, settings: settings,
            configureServices: services => services.AddSingleton<ICriteriaJudge>(judge));
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the first request was never cleared");

        var first = await FindAsync(database, a.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, RunNowService.RunNowTimeoutReason), (first.LastStatus, first.FailureReason));
        var raw = await RawOffersAsync(database, a.ArchiveKey);
        Assert.Equal(ids, raw.Select(r => r.ExternalId));
        var extracted = await ExtractedIdsAsync(database, raw);
        var checkedIds = await CheckedIdsAsync(database, raw);
        // Offers 1 and 2 were finished before the timeout; offer 3's answer arrived after it and was saved too.
        Assert.Equal(["r01", "r02", "r03"], extracted);
        Assert.Equal(["r01", "r02", "r03"], checkedIds);
        Assert.Equal(3, extraction.Calls.Count);
        Assert.Equal(3, judge.Calls.Count);
        Assert.Empty(extraction.CallsFor("synthetic-r04").Concat(extraction.CallsFor("synthetic-r05")));

        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        await time.WaitForPollTimerAsync(2).WaitAsync(WaitLimit);
        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the second request was never cleared");
        await host.StopAsync();

        // The second run judged and extracted only r04 and r05; every offer now has its extraction.
        foreach (var id in ids)
        {
            Assert.Single(extraction.CallsFor($"synthetic-{id}"));
            Assert.Single(judge.Calls, text => text.Contains($"synthetic-{id}", StringComparison.Ordinal));
        }

        Assert.Equal(ids, await ExtractedIdsAsync(database, raw));
        var second = await FindAsync(database, a.Id);
        Assert.NotEqual(RunNowService.RunNowTimeoutReason, second.FailureReason);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, second.LastStatus);
    }

    private static async Task<List<RawOffer>> RawOffersAsync(string database, string archiveKey)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.RawOffers.AsNoTracking().Where(r => r.Source == archiveKey).OrderBy(r => r.ExternalId).ToListAsync();
    }

    private static async Task<List<string>> ExtractedIdsAsync(string database, List<RawOffer> raw)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var rows = await context.OfferExtractions.AsNoTracking().ToListAsync();
        return raw.Where(r => rows.Any(e => e.RawOfferId == r.Id && e.ContentHash == r.ContentHash && e.Status == ExtractionStatus.Succeeded))
            .Select(r => r.ExternalId).ToList();
    }

    private static async Task<List<string>> CheckedIdsAsync(string database, List<RawOffer> raw)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var rows = await context.OfferCriteriaChecks.AsNoTracking().ToListAsync();
        return raw.Where(r => rows.Any(c => c.RawOfferId == r.Id && c.ContentHash == r.ContentHash && c.Outcome == CriteriaCheckOutcome.Checked))
            .Select(r => r.ExternalId).ToList();
    }

    /// <summary>A criteria judge that records every offer text and answers 'meets'; it ignores the token.</summary>
    private sealed class CountingJudge : ICriteriaJudge
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> Calls => [.. _calls];

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _calls.Enqueue(offerText);
            var verdict = new CriterionVerdict("c1", CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.97, 0.02, 0.01));
            return Task.FromResult(new CriteriaJudgment([verdict], 0.00001m, null));
        }
    }

    /// <summary>
    /// An extraction client that answers each offer of <c>ids</c> with a valid extraction and, during its numbered call
    /// (from 1), runs a scripted action before answering; it ignores the token.
    /// </summary>
    private sealed class ResumeExtractionClient(IReadOnlyList<string> ids) : IChatClient
    {
        private readonly ScriptedChatClient _inner = Script(ids);
        private readonly Dictionary<int, Action> _during = [];
        private int _calls;

        public IReadOnlyList<FakeChatCall> Calls => _inner.Calls;

        public IReadOnlyList<FakeChatCall> CallsFor(string marker) => _inner.CallsFor(marker);

        public void During(int call, Action action) => _during[call] = action;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await _inner.GetResponseAsync(messages, options, CancellationToken.None);
            if (_during.TryGetValue(Interlocked.Increment(ref _calls), out var action))
            {
                action();
            }

            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The resume extraction client does not stream.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private static ScriptedChatClient Script(IReadOnlyList<string> ids)
        {
            var client = new ScriptedChatClient();
            foreach (var id in ids)
            {
                client.On($"synthetic-{id}", ScriptedAnswer.Reply(new JsonObject
                {
                    ["title"] = $"Engineer {id}",
                    ["company"] = null,
                    ["seniority"] = null,
                    ["contractTypes"] = new JsonArray(),
                    ["salaryRanges"] = new JsonArray(),
                    ["workMode"] = null,
                    ["locations"] = new JsonArray(),
                    ["requiredSkills"] = new JsonArray(),
                    ["niceToHaveSkills"] = new JsonArray(),
                    ["postedDate"] = null,
                    ["url"] = $"https://example.test/offers/{id}",
                }.ToJsonString(), 0.0001));
            }

            return client;
        }
    }
}
