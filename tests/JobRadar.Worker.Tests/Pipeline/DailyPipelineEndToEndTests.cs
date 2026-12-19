using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// The daily pipeline in the real worker host against a migrated Postgres database, over a temp copy of the synthetic
/// fixture offers and a fictional profile, with scripted extraction, ranking and embedding clients.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class DailyPipelineEndToEndTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string FeedbackUrl = "https://feedback.example.test/digest/feedback";
    private const string EmbeddingModel = "synthetic/embed-pinned";
    private const double ExtractionCostPerCall = 0.001;
    private const double RankingCostPerCall = 0.002;
    private const double EmbeddingCostPerCall = 0.0005;

    private static readonly string[] StageSpans =
        ["pipeline.ingestion", "pipeline.extraction", "pipeline.deduplication", "pipeline.ranking", "pipeline.digest", "pipeline.delivery"];

    // Synthetic signing material, built at run time from parts; never a real one.
    private readonly string _signer = string.Concat(Enumerable.Repeat("synthetic-pipeline-signing-", 2)) + Guid.NewGuid().ToString("N");
    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-pipeline-").FullName;
    private readonly string _profileSentinel = $"profile-sentinel-{Guid.NewGuid():N}";
    private readonly string _offerSentinel = $"offer-sentinel-{Guid.NewGuid():N}";

    private readonly List<IHost> _hosts = [];

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            host.Dispose();
        }

        Directory.Delete(_root, recursive: true);
    }

    // ---- AC1: one digest file with the ranked offers ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWritesOneDigestFileListingTheFixtureOffersInScoreOrderWithReasonsGapsAndBothLinks()
    {
        var run = await ArrangeAsync();

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.NotEmpty(run.Embeddings.Calls);
        var digestId = Assert.IsType<long>(summary.DigestId);
        var expectedPath = Path.Combine(run.DeliveryDirectory, $"digest-{digestId}.html");
        Assert.Equal([expectedPath], Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        var offers = HtmlOffers(await File.ReadAllTextAsync(expectedPath));
        Assert.Equal(
            [
                (Title("002"), "Strong fit for retrieval work.", "Missing: LangGraph"),
                (Title("001"), "Good fit for backend work.", "Missing: Python, Rust"),
                (Title("003"), "Same score, later offer.", "Missing: nothing"),
            ],
            offers.Select(o => (o.Title, o.Reason, o.Gaps)));
        var itemIds = await DigestItemIdsAsync(run.Database, digestId);
        Assert.Equal(offers.Count, itemIds.Count);
        for (var i = 0; i < offers.Count; i++)
        {
            Assert.Matches(TokenLink(), offers[i].UpLink);
            Assert.Matches(TokenLink(), offers[i].DownLink);
            Assert.Equal(new DigestLinkClaims(itemIds[i], DigestVote.Up), DigestLinkToken.Verify(Token(offers[i].UpLink), _signer));
            Assert.Equal(new DigestLinkClaims(itemIds[i], DigestVote.Down), DigestLinkToken.Verify(Token(offers[i].DownLink), _signer));
        }

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(Enum.GetValues<PipelineStage>(), summary.Stages.Select(s => s.Stage));
        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        Assert.Equal(expectedPath, summary.DeliveredPath);

        // M1-T11 AC1: no Llm:Limits are configured here, and no offer failed for being over a limit.
        await using var context = JobRadar.Api.Tests.Support.PostgresContainerFixture.NewContext(run.Database);
        Assert.Empty(await context.OfferExtractions.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Empty(await context.OfferScores.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Equal(3, await context.OfferExtractions.CountAsync(e => e.Status == JobRadar.Core.Storage.ExtractionStatus.Succeeded));
        Assert.Equal(3, await context.OfferScores.CountAsync(s => s.Status == JobRadar.Core.Storage.ScoreStatus.Succeeded));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoLimitsConfiguredTheJobsOwnRequestsPassTheRealOpenRouterAdaptersAndGiveTheSameDigest()
    {
        // M1-T11 AC1: the same fixture offers and profile, but every extraction, ranking and embedding request the
        // jobs build goes through the real OpenRouter clients (request policy, limits, max_tokens) to a recording
        // handler that answers as the scripted clients do. No Llm:Limits setting is configured.
        var handler = new RecordingHttpHandler { Respond = OpenRouterAnswer };
        var run = await ArrangeAsync(openRouter: handler);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        var digestId = Assert.IsType<long>(summary.DigestId);
        var offers = HtmlOffers(await File.ReadAllTextAsync(Path.Combine(run.DeliveryDirectory, $"digest-{digestId}.html")));
        Assert.Equal(
            [
                (Title("002"), "Strong fit for retrieval work.", "Missing: LangGraph"),
                (Title("001"), "Good fit for backend work.", "Missing: Python, Rust"),
                (Title("003"), "Same score, later offer.", "Missing: nothing"),
            ],
            offers.Select(o => (o.Title, o.Reason, o.Gaps)));

        var requests = handler.Requests;
        var chat = requests.Where(r => PathOf(r).EndsWith("/chat/completions", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, chat.Count(r => ModelOf(r) == ExtractionModel));
        Assert.Equal(3, chat.Count(r => ModelOf(r) == RankingModel));
        Assert.All(chat, r => Assert.True(Assert.IsAssignableFrom<JsonValue>(Body(r)["max_tokens"]).GetValue<int>() > 0));
        var embedding = Assert.Single(requests, r => PathOf(r).EndsWith("/embeddings", StringComparison.Ordinal));
        Assert.Equal(3, Assert.IsType<JsonArray>(Body(embedding)["input"]).Count);
        Assert.Equal(7, requests.Count);

        await using var context = JobRadar.Api.Tests.Support.PostgresContainerFixture.NewContext(run.Database);
        Assert.Empty(await context.OfferExtractions.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Empty(await context.OfferScores.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Equal(3, await context.OfferExtractions.CountAsync(e => e.Status == JobRadar.Core.Storage.ExtractionStatus.Succeeded));
        Assert.Equal(3, await context.OfferScores.CountAsync(s => s.Status == JobRadar.Core.Storage.ScoreStatus.Succeeded));
    }

    private const string ExtractionModel = "synthetic/extract-pinned";
    private const string RankingModel = "synthetic/rank-pinned";
    private static readonly string[] FixtureNumbers = ["001", "002", "003"];

    private static JsonObject Body(RecordedLlmRequest request) => Assert.IsType<JsonObject>(JsonNode.Parse(request.Body));

    private static string PathOf(RecordedLlmRequest request) => Assert.IsType<Uri>(request.Uri).AbsolutePath;

    private static string? ModelOf(RecordedLlmRequest request) => Body(request)["model"]?.GetValue<string>();

    /// <summary>
    /// Answers like the scripted clients: extraction and ranking by the fixture marker in the user message, and one
    /// orthogonal vector per embedding input (so no two fixture offers are similar).
    /// </summary>
    private static HttpResponseMessage OpenRouterAnswer(RecordedLlmRequest request)
    {
        var body = Body(request);
        if (PathOf(request).EndsWith("/embeddings", StringComparison.Ordinal))
        {
            var inputs = Assert.IsType<JsonArray>(body["input"]).Count;
            var data = new JsonArray();
            for (var i = 0; i < inputs; i++)
            {
                var vector = new JsonArray();
                for (var d = 0; d < inputs; d++)
                {
                    vector.Add(d == i ? 1f : 0f);
                }

                data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = vector });
            }

            return RecordingHttpHandler.Json(HttpStatusCode.OK, new JsonObject
            {
                ["object"] = "list",
                ["model"] = EmbeddingModel,
                ["data"] = data,
                ["usage"] = new JsonObject { ["prompt_tokens"] = inputs, ["total_tokens"] = inputs, ["cost"] = EmbeddingCostPerCall },
            }.ToJsonString());
        }

        var user = string.Join('\n', Assert.IsType<JsonArray>(body["messages"])
            .Select(m => Assert.IsType<JsonObject>(m))
            .Where(m => m["role"]?.GetValue<string>() == "user")
            .Select(m => Assert.IsAssignableFrom<JsonNode>(m["content"]).ToJsonString()));
        var fixture = FixtureNumbers.Single(f => user.Contains($"synthetic-{f}", StringComparison.Ordinal));
        var (answer, cost) = ModelOf(request) == ExtractionModel
            ? (ExtractionAnswer(fixture), ExtractionCostPerCall)
            : fixture switch
            {
                "001" => (RankingAnswer(70, "Good fit for backend work.", ["Python", "Rust"]), RankingCostPerCall),
                "002" => (RankingAnswer(90, "Strong fit for retrieval work.", ["LangGraph"]), RankingCostPerCall),
                _ => (RankingAnswer(70, "Same score, later offer.", []), RankingCostPerCall),
            };
        var usage = $"{{\"prompt_tokens\":100,\"completion_tokens\":20,\"total_tokens\":120,\"cost\":{cost.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}}}";
        return RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(answer, usage));
    }

    // ---- AC2: spans per stage with cost, under one run span --------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunHasOnePipelineRunSpanWithAChildSpanPerStageCarryingStageAndCostTags()
    {
        var run = await ArrangeAsync();

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var root = Assert.Single(run.Spans.Spans, s => s.Activity.DisplayName == DailyPipeline.RunSpanName).Activity;
        var stages = run.Spans.Spans.Select(s => s.Activity).Where(a => a.ParentSpanId == root.SpanId).ToList();
        Assert.Equal(StageSpans, stages.OrderBy(a => a.StartTimeUtc).Select(a => a.DisplayName));
        foreach (var span in stages.Append(root))
        {
            Assert.True(span.IsStopped);
            Assert.Equal(ActivityStatusCode.Unset, span.Status);
        }

        foreach (var span in stages)
        {
            Assert.Equal(span.DisplayName["pipeline.".Length..], span.GetTagItem(DailyPipeline.StageTag));
            Assert.True(span.Duration > TimeSpan.Zero, $"{span.DisplayName} has no duration");
        }

        double Cost(string name) => Assert.IsType<double>(stages.Single(a => a.DisplayName == name).GetTagItem(DailyPipeline.CostTag));
        Assert.Equal(3 * ExtractionCostPerCall, Cost("pipeline.extraction"), 9);
        Assert.Equal(EmbeddingCostPerCall, Cost("pipeline.deduplication"), 9);
        Assert.Equal(3 * RankingCostPerCall, Cost("pipeline.ranking"), 9);
        Assert.Equal((double)summary[PipelineStage.Extraction].CostUsd, Cost("pipeline.extraction"));
        Assert.Equal((double)summary[PipelineStage.Deduplication].CostUsd, Cost("pipeline.deduplication"));
        Assert.Equal((double)summary[PipelineStage.Ranking].CostUsd, Cost("pipeline.ranking"));
        Assert.True(Cost("pipeline.deduplication") > 0);
        Assert.Equal(0d, Cost("pipeline.ingestion"));
        Assert.Equal(0d, Cost("pipeline.digest"));
        Assert.Equal(0d, Cost("pipeline.delivery"));
        var total = Assert.IsType<double>(root.GetTagItem(DailyPipeline.CostTag));
        Assert.Equal((3 * ExtractionCostPerCall) + EmbeddingCostPerCall + (3 * RankingCostPerCall), total, 9);
        Assert.Equal((double)summary.TotalCostUsd, total);
        Assert.Equal(true, root.GetTagItem(DailyPipeline.OnTimeTag));
        Assert.Equal(true, root.GetTagItem(DailyPipeline.CostCompleteTag));
        Assert.True(summary.CostComplete);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADeduplicationStageThatFailsAfterAPaidEmbeddingBatchKeepsTheSubtotalAndMarksTheRunCostIncomplete()
    {
        // 17 offers make two embedding batches of 16 and 1; the first is paid for, the second throws.
        var run = await ArrangeAsync(
            offerCount: 17,
            embeddings: new ScriptedEmbeddingGenerator()
                .WithCostPerCall(EmbeddingCostPerCall)
                .ThrowOnCall(2, new InvalidOperationException("synthetic embedding failure")));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(2, run.Embeddings.Calls.Count);
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Deduplication].Status);
        Assert.False(summary.CostComplete);
        Assert.Equal(17 * (decimal)ExtractionCostPerCall, summary.TotalCostUsd);
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.Equal(false, root.GetTagItem(DailyPipeline.CostCompleteTag));
        Assert.Equal(17 * ExtractionCostPerCall, Assert.IsType<double>(root.GetTagItem(DailyPipeline.CostTag)), 9);
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Error
            && e.Message.Contains("did not deliver", StringComparison.Ordinal)
            && e.State.Any(p => p.Key == "CostComplete" && Equals(p.Value, false)));
    }

    // ---- A stage cancelled by its own token (not the caller's) is a failed stage --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStageCancelledByItsOwnTimeoutIsAFailedStageWithErrorSpansNotAnEscapedCancellation()
    {
        using var timedOut = new CancellationTokenSource();
        await timedOut.CancelAsync();
        var run = await ArrangeAsync(rankingException: new TaskCanceledException("synthetic timeout", null, timedOut.Token));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ranking].Status);
        Assert.Equal(nameof(TaskCanceledException), summary[PipelineStage.Ranking].ErrorType);
        Assert.False(summary.Delivered);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, "pipeline.ranking").Status);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, DailyPipeline.RunSpanName).Status);
        Assert.False(summary.CostComplete);
    }

    // ---- AC3, AC11: a failing ranking stage stops the run before the digest -----------------------------------

    public static TheoryData<string, string> RankingFailures => new()
    {
        { "ranking client throws", nameof(InvalidOperationException) },
        { "profile missing", "ProfileLoadException" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(RankingFailures))]
    public async Task AFailedRankingStageIsLoggedAndMarkedOnItsSpanAndNothingIsComposedOrDelivered(string failure, string exceptionType)
    {
        var run = await ArrangeAsync(
            throwFromRanking: failure == "ranking client throws",
            withProfile: failure != "profile missing");

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var ranking = SingleSpan(run, "pipeline.ranking");
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.Equal(ActivityStatusCode.Error, ranking.Status);
        Assert.Equal(ActivityStatusCode.Error, root.Status);
        Assert.Equal(exceptionType, ranking.GetTagItem(DailyPipeline.ErrorTypeTag));
        Assert.DoesNotContain(run.Spans.Spans, s => s.Activity.DisplayName is "pipeline.digest" or "pipeline.delivery");
        var errors = run.Logs.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        Assert.Contains(errors, e => e.Message.Contains("ranking", StringComparison.Ordinal) && e.Message.Contains(exceptionType, StringComparison.Ordinal));
        AssertNoSentinelIn(errors);
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.Equal(0, await DigestRowsAsync(run.Database));
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ranking].Status);
        Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Digest].Status);
        Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Delivery].Status);
        Assert.False(summary.Delivered);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedRunIsNotOnTimeAndItsErrorLogSaysTheDigestWasNotDeliveredNamingTheStage()
    {
        var run = await ArrangeAsync(throwFromRanking: true);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.False(summary.Delivered);
        Assert.False(summary.OnTime);
        Assert.Equal(false, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Error
            && e.Message.Contains("did not deliver", StringComparison.Ordinal)
            && e.Message.Contains("ranking", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Logs.Entries, e => e.Message.Contains("on time", StringComparison.Ordinal) || e.Message.Contains(" late", StringComparison.Ordinal));
    }

    // ---- AC4: a failed source fails ingestion ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASourceWhoseDirectoryIsMissingFailsTheIngestionStageAndNothingElseRuns()
    {
        var run = await ArrangeAsync(sourceDirectory: Path.Combine(_root, "no-such-directory"));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, "pipeline.ingestion").Status);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, DailyPipeline.RunSpanName).Status);
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Error
            && e.Category == typeof(DailyPipeline).FullName
            && e.Message.Contains("ingestion", StringComparison.Ordinal)
            && e.Message.Contains("fixture", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Spans.Spans, s => StageSpans.Skip(1).Contains(s.Activity.DisplayName));
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ingestion].Status);
        Assert.All(summary.Stages.Skip(1), s => Assert.Equal(PipelineStageStatus.NotRun, s.Status));
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.Equal(0, await DigestRowsAsync(run.Database));
    }

    // ---- AC5: a blank delivery directory starts the host and fails delivery ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABlankDeliveryDirectoryStartsTheHostAndFailsTheDeliveryStageNamingTheSettingAndTheDigest()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var run = await ArrangeAsync(deliveryDirectory: string.Empty, time: time);

        await run.Host.StartAsync();
        PipelineRunSummary summary;
        try
        {
            summary = await run.Pipeline.RunAsync(time.GetUtcNow().AddHours(1), CancellationToken.None);
        }
        finally
        {
            await run.Host.StopAsync();
        }

        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, "pipeline.delivery").Status);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, DailyPipeline.RunSpanName).Status);
        var digestId = Assert.IsType<long>(summary.DigestId);
        var errors = run.Logs.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        Assert.Contains(errors, e => e.Message.Contains(DigestDeliveryOptions.DirectorySetting, StringComparison.Ordinal)
            && e.State.Any(p => p.Key == "DigestId" && p.Value is long id && id == digestId));
        Assert.DoesNotContain(errors, e => e.AllText().Any(t => t.Contains(_signer, StringComparison.Ordinal)));
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Delivery].Status);
        Assert.False(summary.Delivered);
        Assert.Empty(Directory.GetFiles(_root, "digest-*", SearchOption.AllDirectories));
    }

    // ---- AC6: a quiet day still delivers an empty digest -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoEnabledSourceEveryStageSucceedsAndOneDigestFileSaysNoOfferMatches()
    {
        var run = await ArrangeAsync(sourceEnabled: false);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        var file = Assert.Single(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.Contains("No new offers match your profile today.", await File.ReadAllTextAsync(file), StringComparison.Ordinal);
    }

    // ---- AC10: on time or late against the deadline ---------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunFinishingExactlyAtTheDeadlineIsOnTimeAndLogsItAtInformation()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero));
        var run = await ArrangeAsync(time: time);

        var summary = await run.Pipeline.RunAsync(time.GetUtcNow(), CancellationToken.None);

        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("on time", StringComparison.Ordinal));
        Assert.Equal(true, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADigestDeliveredAtTheDeadlineIsOnTimeEvenWhenLoggingAfterDeliveryPassesTheDeadline()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero));
        var run = await ArrangeAsync(time: time, slowLogger: new ClockAdvancingLoggerProvider(time, "Pipeline stage {Stage} succeeded", "delivery", TimeSpan.FromMinutes(5)));
        var deadline = time.GetUtcNow();

        var summary = await run.Pipeline.RunAsync(deadline, CancellationToken.None);

        Assert.True(time.GetUtcNow() > deadline);
        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        Assert.Equal(true, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunFinishingAfterTheDeadlineStillDeliversButIsLateAndLogsAWarningWithTheDeadline()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero));
        var run = await ArrangeAsync(time: time);
        var deadline = time.GetUtcNow().AddMinutes(-1);

        var summary = await run.Pipeline.RunAsync(deadline, CancellationToken.None);

        Assert.True(summary.Delivered);
        Assert.Single(Directory.GetFiles(run.DeliveryDirectory));
        Assert.False(summary.OnTime);
        var warning = Assert.Single(run.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName);
        Assert.Contains("late", warning.Message, StringComparison.Ordinal);
        Assert.Contains(warning.State, p => p.Key == "Deadline" && Equals(p.Value, deadline));
        Assert.Equal(false, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
    }

    // ---- #63 AC4: a closed private-data guard skips ranking, composition and delivery ------------------------------

    /// <summary>The closed configurations of #63 AC3 (a), (b), (d) and (e): host environment, Railway markers, flag.</summary>
    public static TheoryData<string, string, string?, string?, PrivateDataLockReason> ClosedGuards => new()
    {
        { "a: no markers outside Development", "Production", null, "true", PrivateDataLockReason.MissingMarkers },
        { "b: Development with a Railway marker", "Development", "staging", "true", PrivateDataLockReason.ConflictingSignals },
        { "d: staging with the flag false", "Production", "staging", "false", PrivateDataLockReason.StagingNotEnabled },
        { "d: staging with the flag missing", "Production", "staging", null, PrivateDataLockReason.StagingNotEnabled },
        { "d: staging with an unparsable flag", "Production", "staging", "yes", PrivateDataLockReason.StagingNotEnabled },
        { "e: production with the flag", "Production", "production", "true", PrivateDataLockReason.Production },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(ClosedGuards))]
    public async Task WithTheGuardClosedIngestionExtractionAndDedupRunWhileRankingDigestAndDeliveryAreSkippedAndNoPrivateRowOrFileChanges(
        string configuration, string environment, string? railwayName, string? flag, PrivateDataLockReason reason)
    {
        var railway = new FixedEnvironmentVariables();
        railway.Set(PrivateDataGuard.EnvironmentNameVariable, railwayName);
        var run = await ArrangeAsync(environment: environment, railway: railway, privateDataEnabled: flag);
        await SeedPrivateRowsAsync(run.Database);
        var before = await PrivateRowsAsync(run.Database);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(
            [PipelineStageStatus.Succeeded, PipelineStageStatus.Succeeded, PipelineStageStatus.Succeeded,
             PipelineStageStatus.Skipped, PipelineStageStatus.Skipped, PipelineStageStatus.Skipped],
            summary.Stages.Select(s => s.Status));
        var counts = await CountsAsync(run.Database);
        Assert.True(counts.Offers >= 4, configuration);
        Assert.Equal(counts.Offers, counts.Grouped);
        Assert.Equal(before, await PrivateRowsAsync(run.Database));
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.False(summary.Delivered);
        Assert.Null(summary.DigestId);
        Assert.Null(summary.DeliveredPath);
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.Equal(reason.ToString(), root.GetTagItem(DailyPipeline.PrivateDataTag));
        Assert.Equal(ActivityStatusCode.Unset, root.Status);
        Assert.DoesNotContain(run.Spans.Spans, s => s.Activity.DisplayName is "pipeline.ranking" or "pipeline.digest" or "pipeline.delivery" or "profile.load");
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level >= LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName);
        Assert.DoesNotContain(run.Logs.Entries, e => e.Message.Contains("did not deliver", StringComparison.Ordinal));
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Information
            && e.Category == typeof(DailyPipeline).FullName
            && e.State.Any(p => p.Key == "PrivateDataReason" && Equals(p.Value, reason.ToString())));
        Assert.Empty(run.Ranking.Calls);
    }

    // ---- #63 AC10: the guard is evaluated for every run on one host ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnOneHostAClosedRunAnOpenRunAndAClosedRunFollowTheGuardEachTime()
    {
        var railway = new FixedEnvironmentVariables();
        var run = await ArrangeAsync(railway: railway, privateDataEnabled: "true");
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.Equal(PipelineStageStatus.Skipped, first[PipelineStage.Ranking].Status);
        Assert.Equal(0, (await CountsAsync(run.Database)).Scores);

        railway.Set(PrivateDataGuard.EnvironmentNameVariable, "staging");
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.All(second.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.True(second.Delivered);
        Assert.Single(Directory.GetFiles(run.DeliveryDirectory));
        var item = (await DigestItemIdsAsync(run.Database, Assert.IsType<long>(second.DigestId)))[0];
        await using (var connection = new NpgsqlConnection(run.Database))
        {
            await connection.OpenAsync();
            await using var vote = new NpgsqlCommand("INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (@item, 'Up', now())", connection);
            vote.Parameters.AddWithValue("item", item);
            await vote.ExecuteNonQueryAsync();
        }

        var afterOpen = await PrivateRowsAsync(run.Database);
        var callsAfterOpen = run.Ranking.Calls.Count;

        configuration[PrivateDataGuard.EnabledSetting] = "false";
        var third = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(
            [PipelineStageStatus.Skipped, PipelineStageStatus.Skipped, PipelineStageStatus.Skipped],
            third.Stages.Skip(3).Select(s => s.Status));
        Assert.Equal(PipelineStageStatus.Succeeded, third[PipelineStage.Deduplication].Status);
        Assert.Equal(afterOpen, await PrivateRowsAsync(run.Database));
        Assert.Equal(callsAfterOpen, run.Ranking.Calls.Count);
        Assert.Single(Directory.GetFiles(run.DeliveryDirectory));
        var runs = run.Spans.Spans.Where(s => s.Activity.DisplayName == DailyPipeline.RunSpanName).Select(s => s.Activity).OrderBy(a => a.StartTimeUtc).ToList();
        Assert.Equal(
            [nameof(PrivateDataLockReason.MissingMarkers), null, nameof(PrivateDataLockReason.StagingNotEnabled)],
            runs.Select(a => a.GetTagItem(DailyPipeline.PrivateDataTag) as string));
    }

    // ---- Arrangement ------------------------------------------------------------------------------------------------

    private sealed record ArrangedRun(
        IHost Host,
        IDailyPipeline Pipeline,
        string Database,
        string DeliveryDirectory,
        ScriptedEmbeddingGenerator Embeddings,
        InMemorySpans Spans,
        CollectingLoggerProvider Logs,
        ScriptedChatClient Ranking);

    private static string Title(string fixture) => $"Synthetic Engineer {fixture}";

    /// <summary>
    /// A migrated database and the real worker host over the shipped appsettings.json, with: the fixture source over a
    /// temp copy of the synthetic offers, a fictional profile, synthetic digest settings, a temp delivery directory, a
    /// pinned synthetic embedding model, and scripted extraction, ranking and embedding clients that report costs. The
    /// host runs as deployed (Production) with substituted Railway staging markers and <c>PrivateData:Enabled=true</c>,
    /// so the private-data guard is open, unless the test passes another environment, markers or flag.
    /// </summary>
    private async Task<ArrangedRun> ArrangeAsync(
        bool throwFromRanking = false,
        bool withProfile = true,
        bool sourceEnabled = true,
        string? sourceDirectory = null,
        string? deliveryDirectory = null,
        TimeProvider? time = null,
        Exception? rankingException = null,
        int offerCount = 0,
        ScriptedEmbeddingGenerator? embeddings = null,
        ILoggerProvider? slowLogger = null,
        RecordingHttpHandler? openRouter = null,
        string environment = "Production",
        FixedEnvironmentVariables? railway = null,
        string? privateDataEnabled = "true")
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var fixtures = Directory.CreateDirectory(Path.Combine(_root, "fixtures")).FullName;
        if (offerCount == 0)
        {
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"), "*.json"))
            {
                File.Copy(file, Path.Combine(fixtures, Path.GetFileName(file)));
            }
        }

        var delivery = deliveryDirectory ?? Directory.CreateDirectory(Path.Combine(_root, "delivery")).FullName;
        var extraction = new ScriptedChatClient();
        var ranking = new ScriptedChatClient();
        foreach (var (fixture, score, reason, gaps) in new[]
        {
            ("001", 70, "Good fit for backend work.", new[] { "Python", "Rust" }),
            ("002", 90, "Strong fit for retrieval work.", new[] { "LangGraph" }),
            ("003", 70, "Same score, later offer.", Array.Empty<string>()),
        })
        {
            var marker = $"synthetic-{fixture}";
            extraction.On(marker, ScriptedAnswer.Reply(ExtractionAnswer(fixture), ExtractionCostPerCall));
            ranking.On(marker, throwFromRanking
                ? ScriptedAnswer.Throw(new InvalidOperationException($"synthetic ranking failure {_offerSentinel}"))
                : rankingException is not null
                    ? ScriptedAnswer.Throw(rankingException)
                    : ScriptedAnswer.Reply(RankingAnswer(score, reason, gaps), RankingCostPerCall));
        }

        // Generated synthetic offers with distinct titles, companies and URLs, so none are exact duplicates.
        for (var i = 0; i < offerCount; i++)
        {
            var fixture = (101 + i).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var marker = $"synthetic-{fixture}";
            await File.WriteAllTextAsync(Path.Combine(fixtures, $"offer-{fixture}.json"), new JsonObject
            {
                ["externalId"] = marker,
                ["url"] = $"https://example.test/offers/{marker}",
                ["content"] = $"Made-up offer {marker} for tests from Fictional Company {fixture}.",
            }.ToJsonString());
            extraction.On(marker, ScriptedAnswer.Reply(ExtractionAnswer(fixture), ExtractionCostPerCall));
            ranking.On(marker, ScriptedAnswer.Reply(RankingAnswer(50, "Generated offer.", []), RankingCostPerCall));
        }

        embeddings ??= new ScriptedEmbeddingGenerator().WithCostPerCall(EmbeddingCostPerCall);
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            ["Ingestion:Sources:fixture:Enabled"] = sourceEnabled ? "true" : "false",
            ["Ingestion:Sources:fixture:Directory"] = sourceDirectory ?? fixtures,
            [TelemetryTestSettings.ProfilePath] = withProfile ? WriteProfile() : string.Empty,
            [TelemetryTestSettings.LlmEmbeddingModel] = EmbeddingModel,
            ["Digest:LinkSigningKey"] = _signer,
            ["Digest:FeedbackBaseUrl"] = FeedbackUrl,
            ["Digest:Delivery:Directory"] = delivery,
            [PrivateDataGuard.EnabledSetting] = privateDataEnabled,
        };
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", environment]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
        if (time is not null)
        {
            builder.Services.AddSingleton(time);
        }

        if (openRouter is null)
        {
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, extraction);
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, ranking);
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
        }
        else
        {
            // The real OpenRouter clients, over the recording handler and a synthetic key.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [TelemetryTestSettings.LlmExtractionModel] = ExtractionModel,
                [TelemetryTestSettings.LlmRankingModel] = RankingModel,
            });
            builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("pipeline")));
            builder.Services.AddHttpClient(LlmServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => openRouter);
        }
        var spans = new InMemorySpans();
        spans.AttachTo(builder.Services);
        var logs = new CollectingLoggerProvider();
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        if (slowLogger is not null)
        {
            builder.Logging.AddProvider(slowLogger);
        }
        var host = builder.Build();
        _hosts.Add(host);

        // The tracer provider listens only once it is resolved; the tests that don't start the host resolve it here.
        _ = host.Services.GetRequiredService<TracerProvider>();
        return new ArrangedRun(host, host.Services.GetRequiredService<IDailyPipeline>(), database, delivery, embeddings, spans, logs, ranking);
    }

    private string WriteProfile()
    {
        var path = Path.Combine(_root, $"profile-{Guid.NewGuid():N}.md");
        File.WriteAllText(path, $"""
            ## CV summary
            Peregrine Mossbank (fictional) charts imaginary canals. {_profileSentinel}

            ## Must-haves
            - Ranking work on large text collections

            ## Deal-breakers
            - skill: COBOL

            ## Preferences
            - Small teams

            """);
        return path;
    }

    private static string ExtractionAnswer(string fixture) => new JsonObject
    {
        ["title"] = Title(fixture),
        ["company"] = $"Fictional Company {fixture}",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = new JsonArray(),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray($"Invented City {fixture}"),
        ["requiredSkills"] = new JsonArray("C#"),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = $"https://example.test/offers/synthetic-{fixture}",
    }.ToJsonString();

    private static string RankingAnswer(int score, string reason, string[] gaps) => new JsonObject
    {
        ["score"] = score,
        ["reason"] = reason,
        ["gaps"] = new JsonArray(gaps.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray()),
    }.ToJsonString();

    private void AssertNoSentinelIn(IEnumerable<CapturedLogEntry> entries)
    {
        foreach (var text in entries.SelectMany(e => e.AllText()))
        {
            Assert.DoesNotContain(_profileSentinel, text, StringComparison.Ordinal);
            Assert.DoesNotContain(_offerSentinel, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Synthetic Engineer", text, StringComparison.Ordinal);
        }
    }

    private static async Task<List<long>> DigestItemIdsAsync(string database, long digestId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.DigestItems.Where(i => i.DigestId == digestId).OrderBy(i => i.Position).Select(i => i.Id).ToListAsync();
    }

    private static string Token(string link) => link[(FeedbackUrl + "?token=").Length..];

    /// <summary>
    /// A logger that stands in for a slow log sink: when an entry with <paramref name="template"/> and the given
    /// stage is written, it advances the fake clock by <paramref name="delay"/>.
    /// </summary>
    private sealed class ClockAdvancingLoggerProvider(FakeTimeProvider time, string template, string stage, TimeSpan delay) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(time, template, stage, delay);

        public void Dispose()
        {
        }

        private sealed class Logger(FakeTimeProvider time, string template, string stage, TimeSpan delay) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs
                    && pairs.Any(p => p.Key == "{OriginalFormat}" && p.Value is string format && format.StartsWith(template, StringComparison.Ordinal))
                    && pairs.Any(p => p.Key == "Stage" && Equals(p.Value, stage)))
                {
                    time.Advance(delay);
                }
            }
        }
    }

    private static Activity SingleSpan(ArrangedRun run, string name) =>
        Assert.Single(run.Spans.Spans, s => s.Activity.DisplayName == name).Activity;

    /// <summary>
    /// Seeds private rows the pipeline must not touch while the guard is closed: one extracted offer with a score, a
    /// digest with that offer as its item, and a 👍 rating of the item.
    /// </summary>
    private static async Task SeedPrivateRowsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            WITH raw AS (
                INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
                VALUES ('seeded', 'seeded-private-1', now(), 'Made-up seeded offer for tests.', repeat('b', 64)) RETURNING id),
            extracted AS (
                INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, cost_usd, extracted_at)
                SELECT id, repeat('b', 64), 'Succeeded', 1, 0.001, now() FROM raw RETURNING raw_offer_id),
            offer AS (
                INSERT INTO offers (raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills, dedup_group_id)
                SELECT raw_offer_id, 'Seeded Synthetic Engineer', 'https://example.test/offers/seeded-private-1', '{B2B}', '{}', '{C#}', '{}', gen_random_uuid() FROM extracted RETURNING id),
            score AS (
                INSERT INTO offer_scores (offer_id, profile_version, content_hash, status, score, reason, gaps, attempts, cost_usd, scored_at)
                SELECT id, repeat('c', 64), repeat('b', 64), 'Succeeded', 77, 'Seeded reason.', '{Seeded gap}', 1, 0.001, now() FROM offer RETURNING offer_id),
            digest AS (
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('c', 64), 1) RETURNING id),
            item AS (
                INSERT INTO digest_items (digest_id, offer_id, position, score)
                SELECT digest.id, score.offer_id, 1, 77 FROM digest, score RETURNING id)
            INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) SELECT id, 'Up', now() FROM item;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every column of every row of the private tables, with its row version (<c>xmin</c>), so any write shows.</summary>
    private static async Task<List<string>> PrivateRowsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'offer_scores ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM offer_scores t
            UNION ALL SELECT 'digests ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digests t
            UNION ALL SELECT 'digest_items ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digest_items t
            UNION ALL SELECT 'digest_feedback ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digest_feedback t
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task<(long Offers, long Grouped, long Scores)> CountsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT count(*) FROM offers), (SELECT count(*) FROM offers WHERE dedup_group_id IS NOT NULL), (SELECT count(*) FROM offer_scores)",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task<int> DigestRowsAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.Digests.CountAsync();
    }

    private sealed record RenderedOffer(string Title, string Reason, string Gaps, string UpLink, string DownLink);

    /// <summary>Each offer of the HTML body: its decoded title, reason and gaps, and the 👍 and 👎 hrefs in that order.</summary>
    private static List<RenderedOffer> HtmlOffers(string html) =>
        html.Split("<li class=\"offer\">")[1..].Select(block =>
        {
            block = block[..block.IndexOf("</li>", StringComparison.Ordinal)];
            var fields = Field().Matches(block).ToDictionary(m => m.Groups[2].Value, m => WebUtility.HtmlDecode(m.Groups[3].Value));
            var feedback = Anchor().Matches(block[block.IndexOf("class=\"feedback\"", StringComparison.Ordinal)..]);
            Assert.Equal(2, feedback.Count);
            Assert.Equal("👍", feedback[0].Groups[2].Value);
            Assert.Equal("👎", feedback[1].Groups[2].Value);
            return new RenderedOffer(
                fields["title"],
                fields["reason"],
                fields["gaps"],
                WebUtility.HtmlDecode(feedback[0].Groups[1].Value),
                WebUtility.HtmlDecode(feedback[1].Groups[1].Value));
        }).ToList();

    [GeneratedRegex("^https://feedback\\.example\\.test/digest/feedback\\?token=[A-Za-z0-9_-]+$")]
    private static partial Regex TokenLink();

    [GeneratedRegex("<a href=\"([^\"]*)\">([^<]*)</a>")]
    private static partial Regex Anchor();

    [GeneratedRegex("<(h2|p) class=\"([a-z]+)\">(.*?)</(h2|p)>", RegexOptions.Singleline)]
    private static partial Regex Field();
}
