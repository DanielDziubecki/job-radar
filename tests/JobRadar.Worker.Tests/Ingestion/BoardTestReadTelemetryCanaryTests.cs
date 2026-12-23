using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The test read's field check (#272 AC12): a canary in the listing payload, the offer pages, their URLs and the
/// extraction answer never reaches the test read's spans or the fetcher's logs, which carry only counts and codes.
/// </summary>
public sealed class BoardTestReadTelemetryCanaryTests
{
    private const string BoardHost = "board.jobs.test";
    private const string BoardAddress = "93.184.216.34";

    [Fact]
    public async Task ACanaryInTheListingTheOfferPagesAndTheAnswerNeverReachesTheTestReadsSpansOrLogs()
    {
        var canary = TelemetryCanary.Create().Value;
        await using var board = new LoopbackHttpServer(request => request.Path.StartsWith("/o/", StringComparison.Ordinal)
            ? request.Path.EndsWith("o2", StringComparison.Ordinal)
                ? new ServedResponse(404, canary)
                : ServedResponse.Ok($$"""{"description":"Full offer {{canary}} pay=yes"}""")
            : ServedResponse.Ok(request.Target.Contains("page=1", StringComparison.Ordinal)
                ? "{\"items\":[" + string.Join(',', Enumerable.Range(1, 3).Select(i =>
                    $$"""{"id":"o{{i}}","url":"http://{{BoardHost}}/{{canary}}/o{{i}}","title":"Offer {{canary}}","content":"snippet {{canary}}"}""")) + "]}"
                : "{\"items\":[]}"));
        var extraction = new ScriptedChatClient().Respond(user =>
        {
            var url = user[(user.IndexOf("http://", StringComparison.Ordinal))..];
            url = url[..url.IndexOf('"', StringComparison.Ordinal)];
            var answer = new JsonObject
            {
                ["title"] = $"Offer {canary}",
                ["company"] = canary,
                ["seniority"] = null,
                ["contractTypes"] = new JsonArray(),
                ["salaryRanges"] = new JsonArray(),
                ["workMode"] = null,
                ["locations"] = new JsonArray(),
                ["requiredSkills"] = new JsonArray(canary),
                ["niceToHaveSkills"] = new JsonArray(),
                ["postedDate"] = null,
                ["url"] = url,
            };
            return ScriptedAnswer.Reply(answer.ToJsonString(), 0.001);
        });
        var logs = new CollectingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        using var source = new ActivitySource("BoardTestReadTelemetryCanaryTests");
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is "JobRadar" or "BoardTestReadTelemetryCanaryTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        var testRead = new BoardTestRead(
            new MeetsJudge(), extraction, new EmbeddedOnlyPrompts(), new StrictHostResolver().Map(BoardHost, BoardAddress),
            TimeProvider.System, loggers.CreateLogger<PublicSourceFetcher>(), new RecordingConnector());
        var plan = new ReadPlan(
            ReadMethod.JsonApi, BoardHost, $"http://{BoardHost}:{board.Port}/api?page={{page}}", new ReadPaging(1, 1, 5),
            new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), [],
            new DetailPart(null, $"http://{BoardHost}:{board.Port}/o/{{id}}", new ContentLocator(ContentLocatorKind.JsonPath, "$.description")));
        var settings = new OfferSourceSettings("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);
        var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Other, $"Wish {canary}")]);

        BoardTestReadResult result;
        ActivityTraceId trace;
        using (var root = source.StartActivity("setup"))
        {
            trace = root!.TraceId;
            result = await testRead.RunAsync(settings, plan, criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);
        }

        // Positive proof first: pages were read and extracted, one page failed, and the calls carried the canary.
        Assert.Equal(OfferPagesStatus.Working, result.OfferPages);
        Assert.Equal([null, BoardOfferPageReader.FetchFailedReason, null], result.FieldChecks.Select(c => c.PageReason));
        Assert.Equal(2, extraction.Calls.Count);
        Assert.All(extraction.Calls, c => Assert.Contains(c.Messages, m => m.Text.Contains(canary, StringComparison.Ordinal)));
        var ours = spans.Where(s => s.TraceId == trace).ToList();
        var span = Assert.Single(ours, s => s.OperationName == BoardTestRead.SpanName);
        Assert.Equal(nameof(OfferPagesStatus.Working), span.GetTagItem("jobradar.board_test_read.offer_pages"));
        Assert.Equal(2, span.GetTagItem("jobradar.board_test_read.pages_read"));
        var spanText = ours.SelectMany(s => s.TagObjects.Select(t => $"{t.Key}={t.Value}")
            .Concat([s.DisplayName, s.StatusDescription ?? string.Empty])
            .Concat(s.Events.Select(e => e.Name))).ToList();
        Assert.All(spanText, text => Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase));
        Assert.All(spanText, text => Assert.DoesNotContain(BoardHost, text, StringComparison.OrdinalIgnoreCase));
        Assert.All(logs.Entries.SelectMany(e => e.AllText()), text =>
        {
            Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(BoardHost, text, StringComparison.OrdinalIgnoreCase);
        });
    }

    private sealed class MeetsJudge : ICriteriaJudge
    {
        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken) =>
            Task.FromResult(new CriteriaJudgment(
                criteria.Criteria.Select(c => new CriterionVerdict(
                    c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.8, 0.1, 0.1))).ToList(),
                0.001m,
                null));
    }

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }
}
