using System.Net;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Extraction;
using JobRadar.Core.Grounding;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests.Llm;

/// <summary>
/// The Langfuse prompt provider against a recording fake handler and a fake clock (M1-T7 AC4–AC9).
/// No network, no database.
/// </summary>
public sealed class LangfusePromptProviderTests
{
    private const string BaseUrl = "https://langfuse.example.test";
    private static readonly string[] ProductionLabels = ["production"];

    // ---- AC6: the request path, query and auth ----------------------------------------------------------

    [Fact]
    public async Task ASuccessfulFetchReturnsTheLangfuseTextVersionAndSourceWithBasicAuthAndNoQuery()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-fetch");
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("extraction", 7, "LF extraction text") };
        await using var services = Build(Settings(keys), handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Equal(("extraction", "LF extraction text", "7", "langfuse"), (resolution.Name, resolution.Text, resolution.Version, resolution.Source));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{BaseUrl}/api/public/v2/prompts/extraction", request.Uri?.AbsoluteUri);
        Assert.Equal(keys.Authorization, request.Authorization);
    }

    [Fact]
    public async Task WithoutABaseUrlSettingTheRequestGoesToLangfuseCloud()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-default-url");
        var settings = Settings(keys);
        settings.Remove("Prompts:BaseUrl");
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("extraction", 7, "LF extraction text") };
        await using var services = Build(settings, handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Equal("https://cloud.langfuse.com/api/public/v2/prompts/extraction", Assert.Single(handler.Requests).Uri?.AbsoluteUri);
    }

    [Fact]
    public async Task APinnedVersionIsRequestedAsAVersionQuery()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-version");
        var settings = Settings(keys);
        settings["Prompts:Versions:ranking"] = "4";
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("ranking", 4, "LF ranking text") };
        await using var services = Build(settings, handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("ranking", CancellationToken.None);

        Assert.Equal("LF ranking text", resolution.Text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal($"{BaseUrl}/api/public/v2/prompts/ranking?version=4", request.Uri?.AbsoluteUri);
        Assert.Equal(keys.Authorization, request.Authorization);
    }

    [Fact]
    public async Task AConfiguredLabelIsRequestedAsALabelQuery()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-label");
        var settings = Settings(keys);
        settings["Prompts:Labels:ranking"] = "staging";
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("ranking", 9, "LF staging text") };
        await using var services = Build(settings, handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        await services.GetRequiredService<IPromptProvider>().GetAsync("ranking", CancellationToken.None);

        Assert.Equal($"{BaseUrl}/api/public/v2/prompts/ranking?label=staging", Assert.Single(handler.Requests).Uri?.AbsoluteUri);
    }

    [Fact]
    public async Task WithBothAVersionAndALabelOnlyTheVersionIsRequested()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-version-wins");
        var settings = Settings(keys);
        settings["Prompts:Versions:ranking"] = "4";
        settings["Prompts:Labels:ranking"] = "staging";
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("ranking", 4, "LF ranking text") };
        await using var services = Build(settings, handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        await services.GetRequiredService<IPromptProvider>().GetAsync("ranking", CancellationToken.None);

        Assert.Equal($"{BaseUrl}/api/public/v2/prompts/ranking?version=4", Assert.Single(handler.Requests).Uri?.AbsoluteUri);
    }

    // ---- AC7: the TTL cache ------------------------------------------------------------------------------

    [Fact]
    public async Task ASecondRequestWithinTheTtlHitsTheCacheAndOneAfterTheTtlFetchesAgain()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-cache");
        var settings = Settings(keys);
        settings["Prompts:CacheTtl"] = "00:05:00";
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("extraction", 7, "LF extraction text") };
        var time = new FakeTimeProvider();
        await using var services = Build(settings, handler, time, new CollectingLoggerProvider());
        var provider = services.GetRequiredService<IPromptProvider>();

        await provider.GetAsync("extraction", CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(1));
        var second = await provider.GetAsync("extraction", CancellationToken.None);

        Assert.Single(handler.Requests);
        Assert.Equal("LF extraction text", second.Text);

        time.Advance(TimeSpan.FromMinutes(5));
        await provider.GetAsync("extraction", CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AFailedFetchIsNotCachedSoTheNextCallSendsANewRequest()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-no-fallback-cache");
        var calls = 0;
        var handler = new RecordingHttpHandler
        {
            Respond = _ => Interlocked.Increment(ref calls) == 1
                ? RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}")
                : PromptJson("extraction", 7, "LF extraction text"),
        };
        await using var services = Build(Settings(keys), handler, new FakeTimeProvider(), new CollectingLoggerProvider());
        var provider = services.GetRequiredService<IPromptProvider>();

        var first = await provider.GetAsync("extraction", CancellationToken.None);
        var second = await provider.GetAsync("extraction", CancellationToken.None);

        Assert.Equal("embedded", first.Source);
        Assert.Equal(("LF extraction text", "langfuse"), (second.Text, second.Source));
        Assert.Equal(2, handler.Requests.Count);
    }

    // ---- AC4: every failure falls back to the embedded copy, with no body text in the logs ----------------

    public static TheoryData<string> FailureCases => new()
    {
        "http-500", "transport", "timeout", "chat-type", "blank-prompt", "no-prompt", "not-json", "no-version",
    };

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task AFailedFetchReturnsTheEmbeddedCopyWithOneWarningAndNoResponseBodyInTheLogs(string failure)
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-failure");
        var sentinel = $"body-sentinel-{Guid.NewGuid():N}";
        var settings = Settings(keys);
        HttpMessageHandler handler;
        switch (failure)
        {
            case "http-500":
                handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, $"{{\"error\":\"{sentinel}\"}}") };
                break;
            case "transport":
                handler = new RecordingHttpHandler { Respond = _ => throw new HttpRequestException(sentinel) };
                break;
            case "timeout":
                settings["Prompts:Timeout"] = "00:00:00.200";
                handler = new DelayingHandler();
                break;
            case "chat-type":
                handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, $"{{\"name\":\"extraction\",\"version\":7,\"type\":\"chat\",\"prompt\":[{{\"role\":\"system\",\"content\":\"{sentinel}\"}}]}}") };
                break;
            case "blank-prompt":
                handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, $"{{\"name\":\"extraction\",\"version\":7,\"type\":\"text\",\"prompt\":\"   \"}}") };
                break;
            case "no-prompt":
                handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, $"{{\"name\":\"extraction\",\"version\":7,\"type\":\"text\",\"config\":{{\"note\":\"{sentinel}\"}}}}") };
                break;
            case "not-json":
                handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, sentinel) };
                break;
            default:
                handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, $"{{\"name\":\"extraction\",\"type\":\"text\",\"prompt\":\"{sentinel}\"}}") };
                break;
        }

        var logs = new CollectingLoggerProvider();
        await using var services = Build(settings, handler, new FakeTimeProvider(), logs);

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Equal(("extraction", ExtractionJob.SystemPrompt, "embedded", "embedded"), (resolution.Name, resolution.Text, resolution.Version, resolution.Source));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("extraction", warning.Message, StringComparison.Ordinal);
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task EachPromptNameFallsBackToItsOwnEmbeddedCopy()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-embedded-names");
        var handler = new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}") };
        await using var services = Build(Settings(keys), handler, new FakeTimeProvider(), new CollectingLoggerProvider());
        var provider = services.GetRequiredService<IPromptProvider>();

        Assert.Equal(ExtractionJob.SystemPrompt, (await provider.GetAsync("extraction", CancellationToken.None)).Text);
        Assert.Equal(RankingJob.SystemPrompt, (await provider.GetAsync("ranking", CancellationToken.None)).Text);
        Assert.Equal(OfferScreen.SystemPrompt, (await provider.GetAsync("screening", CancellationToken.None)).Text);
        var tailoring = await provider.GetAsync("tailoring", CancellationToken.None);
        Assert.Equal(("tailoring", CvTailor.SystemPrompt, "embedded", "embedded"),
            (tailoring.Name, tailoring.Text, tailoring.Version, tailoring.Source));
        Assert.Equal("tailoring", EmbeddedPrompts.Names[3]);
    }

    // ---- #129 AC8: the market prompts fall back to their embedded copies ---------------------------------

    [Theory]
    [InlineData("market-classify")]
    [InlineData("market-filters")]
    [InlineData("market-rerank")]
    [InlineData("market-answer")]
    public async Task WithoutLangfuseKeysEachMarketPromptResolvesToItsEmbeddedCopy(string name)
    {
        var handler = new RecordingHttpHandler();
        await using var services = Build(new Dictionary<string, string?>(), handler, new FakeTimeProvider(), new CollectingLoggerProvider());
        var provider = services.GetRequiredService<IPromptProvider>();

        var resolution = await provider.GetAsync(name, CancellationToken.None);

        Assert.Equal((name, "embedded", "embedded"), (resolution.Name, resolution.Version, resolution.Source));
        Assert.False(string.IsNullOrWhiteSpace(resolution.Text));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void TheEmbeddedPromptNamesListTheMarketPromptsThenTheApplicationHelperTheGroundingJudgeTheSourceFilterTheBoardFieldsAndTheBoardSetupAfterTheExistingOnes()
    {
        Assert.Equal(
            ["extraction", "ranking", "screening", "tailoring", "market-classify", "market-filters", "market-rerank", "market-answer", "application-helper", "grounding-judge", "source-filter", "board-fields", "board-setup"],
            EmbeddedPrompts.Names);
    }

    // ---- #238 AC10: the source-filter prompt is embedded and has no phrase table ---------------------------

    [Fact]
    public async Task WithoutLangfuseKeysTheSourceFilterPromptResolvesToItsEmbeddedCopy()
    {
        var handler = new RecordingHttpHandler();
        await using var services = Build(new Dictionary<string, string?>(), handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("source-filter", CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(EmbeddedPrompts.Text("source-filter")));
        Assert.Equal(("source-filter", EmbeddedPrompts.Text("source-filter"), "embedded", "embedded"),
            (resolution.Name, resolution.Text, resolution.Version, resolution.Source));
        Assert.Empty(handler.Requests);
    }

    // ---- #291 AC9: the board-fields prompt is embedded ------------------------------------------------------

    [Fact]
    public async Task WithoutLangfuseKeysTheBoardFieldsPromptResolvesToItsEmbeddedCopy()
    {
        var handler = new RecordingHttpHandler();
        await using var services = Build(new Dictionary<string, string?>(), handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("board-fields", CancellationToken.None);

        Assert.Equal(BoardFieldsStep.SystemPrompt, EmbeddedPrompts.Text("board-fields"));
        Assert.False(string.IsNullOrWhiteSpace(EmbeddedPrompts.Text("board-fields")));
        Assert.Equal(("board-fields", EmbeddedPrompts.Text("board-fields"), "embedded", "embedded"),
            (resolution.Name, resolution.Text, resolution.Version, resolution.Source));
        Assert.Empty(handler.Requests);
    }

    // ---- #264 AC4, AC15: the board-setup prompt is embedded, states the read order and names no real board ---

    [Fact]
    public async Task WithoutLangfuseKeysTheBoardSetupPromptResolvesToItsEmbeddedCopy()
    {
        var handler = new RecordingHttpHandler();
        await using var services = Build(new Dictionary<string, string?>(), handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("board-setup", CancellationToken.None);

        Assert.Equal(BoardSetupAnalyzer.SystemPrompt, EmbeddedPrompts.Text("board-setup"));
        Assert.False(string.IsNullOrWhiteSpace(BoardSetupAnalyzer.SystemPrompt));
        Assert.Equal(("board-setup", BoardSetupAnalyzer.SystemPrompt, "embedded", "embedded"),
            (resolution.Name, resolution.Text, resolution.Version, resolution.Source));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void TheBoardSetupPromptPrefersAJsonApiThenAFeedThenHtmlListingAndAsksForTheDetailPartWhenTheListingLacksFullContent()
    {
        var prompt = BoardSetupAnalyzer.SystemPrompt;

        var api = prompt.IndexOf("1. a public JSON API", StringComparison.Ordinal);
        var feed = prompt.IndexOf("2. else an RSS or Atom feed", StringComparison.Ordinal);
        var html = prompt.IndexOf("3. else the board's HTML listing pages", StringComparison.Ordinal);
        Assert.True(api >= 0 && api < feed && feed < html, "the order JSON API, RSS/Atom, HTML listing is not stated");
        Assert.Contains("When the listing lacks an offer's full content", prompt, StringComparison.Ordinal);
        Assert.Contains("the plan must include the\ndetail part", prompt.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void TheBoardSetupPromptSaysAnHtmlListingsDetailLeavesBothUrlFieldsNullAndOpensTheItemsLink()
    {
        var prompt = BoardSetupAnalyzer.SystemPrompt.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n  ", " ", StringComparison.Ordinal);

        Assert.Contains("for `HtmlListing` both `urlPath` and `urlTemplate` stay null", prompt, StringComparison.Ordinal);
        Assert.Contains("each item's link (from `linkSelector`) is opened as its offer page", prompt, StringComparison.Ordinal);
        Assert.Contains("for `JsonApi` and `Feed` give exactly one of them", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("justjoin")]
    [InlineData("nofluffjobs")]
    [InlineData("linkedin")]
    [InlineData("pracuj")]
    [InlineData("indeed")]
    [InlineData("olx")]
    [InlineData("rocketjobs")]
    [InlineData("bulldogjob")]
    public void TheBoardSetupPromptNamesNoRealBoard(string board)
    {
        Assert.DoesNotContain(board, BoardSetupAnalyzer.SystemPrompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheSourceFilterPromptHasNoSynonymListOrPhraseTable()
    {
        var lines = EmbeddedPrompts.Text("source-filter").Split('\n');

        Assert.DoesNotContain(lines, line => line.Contains('=', StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains('→', StringComparison.Ordinal) || line.Contains("->", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.TrimStart().StartsWith('|'));
    }

    // ---- #140 AC9: the application helper prompt is embedded and tells the model to stay grounded -----------

    [Fact]
    public void TheApplicationHelperPromptIsTheEmbeddedRepoCopyAndRequiresChunkCitations()
    {
        var text = EmbeddedPrompts.Text("application-helper");

        Assert.Equal(ApplicationHelper.SystemPrompt, text);
        Assert.Contains("Use only the supplied chunks", text, StringComparison.Ordinal);
        Assert.Contains("Cite chunk ids on every claim", text, StringComparison.Ordinal);
        Assert.Contains("exactly one sentence", text, StringComparison.Ordinal);
        Assert.Contains("only when `include_cover_letter` is true", text, StringComparison.Ordinal);
        Assert.Contains("""return `{"claims": []}` rather than guess""", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutLangfuseKeysTheApplicationHelperPromptResolvesToItsEmbeddedCopy()
    {
        var handler = new RecordingHttpHandler();
        await using var services = Build(new Dictionary<string, string?>(), handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("application-helper", CancellationToken.None);

        Assert.Equal(("application-helper", ApplicationHelper.SystemPrompt, "embedded", "embedded"),
            (resolution.Name, resolution.Text, resolution.Version, resolution.Source));
        Assert.Empty(handler.Requests);
    }

    // ---- AC5: missing or incomplete keys send nothing ------------------------------------------------------

    public static TheoryData<bool, bool> KeyCases => new() { { false, false }, { true, false }, { false, true } };

    [Theory]
    [MemberData(nameof(KeyCases))]
    public async Task WithoutBothKeysNoRequestIsSentAndTheEmbeddedCopyIsReturned(bool publicKey, bool secretKey)
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-keys");
        var settings = Settings(keys);
        if (!publicKey)
        {
            settings.Remove("Telemetry:Langfuse:PublicKey");
        }

        if (!secretKey)
        {
            settings.Remove("Telemetry:Langfuse:SecretKey");
        }

        var handler = new RecordingHttpHandler();
        await using var services = Build(settings, handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal((ExtractionJob.SystemPrompt, "embedded", "embedded"), (resolution.Text, resolution.Version, resolution.Source));
        var tailoring = await services.GetRequiredService<IPromptProvider>().GetAsync("tailoring", CancellationToken.None);
        Assert.Empty(handler.Requests);
        Assert.Equal((CvTailor.SystemPrompt, "embedded", "embedded"), (tailoring.Text, tailoring.Version, tailoring.Source));
    }

    [Theory]
    [MemberData(nameof(KeyCases))]
    public async Task WithoutBothKeysTheFallbackEmitsOneWarningNamingThePromptAndReasonAndNoKeyMaterial(bool publicKey, bool secretKey)
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-keys-warning");
        var settings = Settings(keys);
        if (!publicKey)
        {
            settings.Remove("Telemetry:Langfuse:PublicKey");
        }

        if (!secretKey)
        {
            settings.Remove("Telemetry:Langfuse:SecretKey");
        }

        var logs = new CollectingLoggerProvider();
        await using var services = Build(settings, new RecordingHttpHandler(), new FakeTimeProvider(), logs);

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Equal("embedded", resolution.Source);
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("extraction", warning.Message, StringComparison.Ordinal);
        Assert.Contains("keys_missing", warning.Message, StringComparison.Ordinal);
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text =>
        {
            Assert.DoesNotContain(keys.PublicValue, text, StringComparison.Ordinal);
            Assert.DoesNotContain(keys.SecretValue, text, StringComparison.Ordinal);
        }));
    }

    // ---- AC8: an invalid BaseUrl sends nothing --------------------------------------------------------------

    public static TheoryData<string> InvalidBaseUrls => new()
    {
        "http://langfuse.example.test",
        "http://127.0.0.1:3000",
        "https://user:pass@langfuse.example.test",
        "https://@langfuse.example.test",
        "https://langfuse.example.test/?x=1",
        "https://langfuse.example.test/#fragment",
        "langfuse.example.test",
        "/path",
    };

    [Theory]
    [MemberData(nameof(InvalidBaseUrls))]
    public async Task AnInvalidBaseUrlSendsNothingAndFallsBackWithAWarningNamingTheSetting(string baseUrl)
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-bad-url");
        var settings = Settings(keys);
        settings["Prompts:BaseUrl"] = baseUrl;
        var handler = new RecordingHttpHandler();
        var logs = new CollectingLoggerProvider();
        await using var services = Build(settings, handler, new FakeTimeProvider(), logs);

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal((ExtractionJob.SystemPrompt, "embedded", "embedded"), (resolution.Text, resolution.Version, resolution.Source));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("Prompts:BaseUrl", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(baseUrl, warning.Message, StringComparison.Ordinal);
    }

    // ---- AC9: an invalid telemetry endpoint does not disable prompts -----------------------------------------

    [Fact]
    public async Task AnInvalidTelemetryLangfuseEndpointLeavesTheExporterDisabledButPromptsStillFetch()
    {
        var keys = SyntheticLangfuseKeys.Create("prompt-bad-otel");
        var settings = Settings(keys);
        settings["Telemetry:Langfuse:Endpoint"] = "not a url";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Assert.False(TelemetryOptions.FromConfiguration(configuration).Resolve().LangfuseEnabled);
        var handler = new RecordingHttpHandler { Respond = _ => PromptJson("extraction", 7, "LF extraction text") };
        await using var services = Build(settings, handler, new FakeTimeProvider(), new CollectingLoggerProvider());

        var resolution = await services.GetRequiredService<IPromptProvider>().GetAsync("extraction", CancellationToken.None);

        Assert.Equal(("LF extraction text", "langfuse"), (resolution.Text, resolution.Source));
        Assert.Equal(keys.Authorization, Assert.Single(handler.Requests).Authorization);
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static Dictionary<string, string?> Settings(SyntheticLangfuseKeys keys) => new()
    {
        ["Telemetry:Langfuse:PublicKey"] = keys.PublicValue,
        ["Telemetry:Langfuse:SecretKey"] = keys.SecretValue,
        ["Prompts:BaseUrl"] = BaseUrl,
    };

    private static HttpResponseMessage PromptJson(string name, int version, string text) =>
        RecordingHttpHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            name,
            version,
            type = "text",
            prompt = text,
            labels = ProductionLabels,
        }));

    private static ServiceProvider Build(
        Dictionary<string, string?> settings, HttpMessageHandler handler, FakeTimeProvider time, CollectingLoggerProvider logs)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton<TimeProvider>(time);
        services.AddJobRadarPrompts(configuration);
        services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    /// <summary>Never answers, so the client's own timeout fires (the way a slow Langfuse would).</summary>
    private sealed class DelayingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
