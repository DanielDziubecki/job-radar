using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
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
        Assert.All(offers, o =>
        {
            Assert.Matches(TokenLink(), o.UpLink);
            Assert.Matches(TokenLink(), o.DownLink);
        });
        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(Enum.GetValues<PipelineStage>(), summary.Stages.Select(s => s.Stage));
        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        Assert.Equal(expectedPath, summary.DeliveredPath);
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
            && e.Message.Contains(digestId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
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

    // ---- Arrangement ------------------------------------------------------------------------------------------------

    private sealed record ArrangedRun(
        IHost Host,
        IDailyPipeline Pipeline,
        string Database,
        string DeliveryDirectory,
        ScriptedEmbeddingGenerator Embeddings,
        InMemorySpans Spans,
        CollectingLoggerProvider Logs);

    private static string Title(string fixture) => $"Synthetic Engineer {fixture}";

    /// <summary>
    /// A migrated database and the real worker host over the shipped appsettings.json, with: the fixture source over a
    /// temp copy of the synthetic offers, a fictional profile, synthetic digest settings, a temp delivery directory, a
    /// pinned synthetic embedding model, and scripted extraction, ranking and embedding clients that report costs.
    /// </summary>
    private async Task<ArrangedRun> ArrangeAsync(
        bool throwFromRanking = false,
        bool withProfile = true,
        bool sourceEnabled = true,
        string? sourceDirectory = null,
        string? deliveryDirectory = null,
        TimeProvider? time = null)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var fixtures = Directory.CreateDirectory(Path.Combine(_root, "fixtures")).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"), "*.json"))
        {
            File.Copy(file, Path.Combine(fixtures, Path.GetFileName(file)));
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
                : ScriptedAnswer.Reply(RankingAnswer(score, reason, gaps), RankingCostPerCall));
        }

        var embeddings = new ScriptedEmbeddingGenerator().WithCostPerCall(EmbeddingCostPerCall);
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
        };
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        if (time is not null)
        {
            builder.Services.AddSingleton(time);
        }

        builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, extraction);
        builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, ranking);
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
        var spans = new InMemorySpans();
        spans.AttachTo(builder.Services);
        var logs = new CollectingLoggerProvider();
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        var host = builder.Build();
        _hosts.Add(host);

        // The tracer provider listens only once it is resolved; the tests that don't start the host resolve it here.
        _ = host.Services.GetRequiredService<TracerProvider>();
        return new ArrangedRun(host, host.Services.GetRequiredService<IDailyPipeline>(), database, delivery, embeddings, spans, logs);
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

    private static Activity SingleSpan(ArrangedRun run, string name) =>
        Assert.Single(run.Spans.Spans, s => s.Activity.DisplayName == name).Activity;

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
