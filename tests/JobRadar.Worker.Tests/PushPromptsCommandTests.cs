using System.Net;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Extraction;
using JobRadar.Core.Grounding;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests;

/// <summary>
/// The worker's <c>push-prompts</c> command against a recording fake Langfuse handler (M1-T7 AC8, AC10).
/// No network, no database.
/// </summary>
public sealed class PushPromptsCommandTests
{
    private const string BaseUrl = "https://langfuse.example.test";

    // ---- AC10: a successful push ------------------------------------------------------------------------

    [Fact]
    public async Task ValidKeysPushTheNineEmbeddedPromptsAsTextWithoutLabelsAndExitZero()
    {
        var keys = SyntheticLangfuseKeys.Create("push-prompts");
        var handler = new RecordingHttpHandler
        {
            Respond = request => RecordingHttpHandler.Json(HttpStatusCode.OK, $"{{\"name\":{JsonSerializer.Serialize(NameOf(request))},\"version\":1,\"type\":\"text\"}}"),
        };

        var run = await RunAsync(Settings(keys), handler);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(13, run.Handler.Requests.Count);
        var expected = new[]
        {
            ("extraction", ExtractionJob.SystemPrompt),
            ("ranking", RankingJob.SystemPrompt),
            ("screening", OfferScreen.SystemPrompt),
            ("tailoring", CvTailor.SystemPrompt),
            ("market-classify", EmbeddedPrompts.Text("market-classify")),
            ("market-filters", EmbeddedPrompts.Text("market-filters")),
            ("market-rerank", EmbeddedPrompts.Text("market-rerank")),
            ("market-answer", EmbeddedPrompts.Text("market-answer")),
            ("application-helper", ApplicationHelper.SystemPrompt),
            ("grounding-judge", GroundingEval.JudgePrompt),
            ("source-filter", EmbeddedPrompts.Text("source-filter")),
            ("board-fields", EmbeddedPrompts.Text("board-fields")),
            ("board-setup", BoardSetupAnalyzer.SystemPrompt),
        };
        foreach (var (request, (name, text)) in run.Handler.Requests.Zip(expected))
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"{BaseUrl}/api/public/v2/prompts", request.Uri?.AbsoluteUri);
            Assert.Equal(keys.Authorization, request.Authorization);
            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal(name, body.RootElement.GetProperty("name").GetString());
            Assert.Equal("text", body.RootElement.GetProperty("type").GetString());
            Assert.Equal(text, body.RootElement.GetProperty("prompt").GetString());
            Assert.False(body.RootElement.TryGetProperty("labels", out _));
        }

        // The logs name the prompts and their returned versions, never the prompt text.
        Assert.All(run.Logs, e => Assert.All(e.AllText(), logText =>
        {
            Assert.DoesNotContain(ExtractionJob.SystemPrompt, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(RankingJob.SystemPrompt, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(OfferScreen.SystemPrompt, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(CvTailor.SystemPrompt, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(ApplicationHelper.SystemPrompt, logText, StringComparison.Ordinal);
        }));
        Assert.Equal(13, run.Logs.Count(e => e.Level == LogLevel.Information && e.Message.Contains("version", StringComparison.Ordinal)));
    }

    // ---- AC10: missing keys send nothing and exit 2 -------------------------------------------------------

    public static TheoryData<bool, bool> KeyCases => new() { { false, false }, { true, false }, { false, true } };

    [Theory]
    [MemberData(nameof(KeyCases))]
    public async Task WithoutBothKeysNothingIsSentAndTheExitIsTwo(bool publicKey, bool secretKey)
    {
        var keys = SyntheticLangfuseKeys.Create("push-prompts-keys");
        var settings = Settings(keys);
        if (!publicKey)
        {
            settings.Remove("Telemetry:Langfuse:PublicKey");
        }

        if (!secretKey)
        {
            settings.Remove("Telemetry:Langfuse:SecretKey");
        }

        var run = await RunAsync(settings, new RecordingHttpHandler());

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Handler.Requests);
    }

    // ---- AC10: a non-2xx answer exits 1 --------------------------------------------------------------------

    [Fact]
    public async Task ANon2xxAnswerExitsOne()
    {
        var keys = SyntheticLangfuseKeys.Create("push-prompts-500");
        var handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}") };

        var run = await RunAsync(Settings(keys), handler);

        Assert.Equal(1, run.ExitCode);
        Assert.Single(run.Handler.Requests);
    }

    [Fact]
    public async Task ATransportFailureExitsOne()
    {
        var keys = SyntheticLangfuseKeys.Create("push-prompts-transport");
        var handler = new RecordingHttpHandler { Respond = _ => throw new HttpRequestException("connection refused") };

        var run = await RunAsync(Settings(keys), handler);

        Assert.Equal(1, run.ExitCode);
    }

    // ---- AC8: an invalid BaseUrl sends nothing and exits 1 -------------------------------------------------

    public static TheoryData<string> InvalidBaseUrls => new()
    {
        "http://langfuse.example.test",
        "https://user:pass@langfuse.example.test",
        "https://langfuse.example.test/?x=1",
        "https://langfuse.example.test/#fragment",
        "langfuse.example.test",
    };

    [Theory]
    [MemberData(nameof(InvalidBaseUrls))]
    public async Task AnInvalidBaseUrlSendsNothingAndExitsOne(string baseUrl)
    {
        var keys = SyntheticLangfuseKeys.Create("push-prompts-bad-url");
        var settings = Settings(keys);
        settings["Prompts:BaseUrl"] = baseUrl;

        var run = await RunAsync(settings, new RecordingHttpHandler());

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Handler.Requests);
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static Dictionary<string, string?> Settings(SyntheticLangfuseKeys keys) => new()
    {
        ["Telemetry:Langfuse:PublicKey"] = keys.PublicValue,
        ["Telemetry:Langfuse:SecretKey"] = keys.SecretValue,
        ["Prompts:BaseUrl"] = BaseUrl,
    };

    private static string NameOf(RecordedLlmRequest request)
    {
        using var body = JsonDocument.Parse(request.Body);
        return body.RootElement.GetProperty("name").GetString() ?? string.Empty;
    }

    private sealed record CommandRun(int ExitCode, IReadOnlyCollection<CapturedLogEntry> Logs, RecordingHttpHandler Handler);

    private static async Task<CommandRun> RunAsync(Dictionary<string, string?> settings, RecordingHttpHandler handler)
    {
        var logs = new CollectingLoggerProvider();
        var exitCode = await WorkerHost.RunAsync(["push-prompts"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        });
        return new CommandRun(exitCode, logs.Entries, handler);
    }
}
