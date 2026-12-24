using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The board's pages, the model's answer and the address never reach exported spans or logs, nor the console, while
/// the board-setup span arrives with only codes and counts (#264 AC14).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class BoardSetupTelemetryCanaryTests
{
    private const string Model = "test/board-setup";

    [Fact]
    public async Task ACanaryInTheBoardsPagesAndInTheAnswerAndTheAddressNeverReachTelemetryOrTheConsole()
    {
        var canary = TelemetryCanary.Create();
        var host = $"{canary.Value.ToLowerInvariant()}.example.test";
        var address = new Uri($"https://{host}/offers-{canary.Value}");
        var pages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [address.AbsoluteUri] = $"<html><body>Engineer {canary.Value}</body></html>",
            [$"https://{host}/robots.txt"] = $"User-agent: *\nDisallow: /{canary.Value}\n",
            [$"https://{host}/jobs-{canary.Value}"] = $"<html><body>Jobs {canary.Value}</body></html>",
            [$"https://{host}/offer-{canary.Value}"] = $"<html><body>Offer {canary.Value}</body></html>",
            [$"https://{host}/{canary.Value}?p=1"] =
                $"<html><body><ul><li class=\"offer\"><a href=\"/offer-{canary.Value}\"><h2>Engineer {canary.Value}</h2></a><p>{canary.Value}</p></li></ul></body></html>",
        };
        var valid = $$"""
            {
              "outcome": "plan",
              "open_url": null,
              "open_kind": null,
              "plan": {
                "method": "HtmlListing", "listingUrlTemplate": "https://{{host}}/{{canary.Value}}?p={page}",
                "paging": { "start": 1, "step": 1, "maxPages": 2 }, "items": null, "searchOptions": [], "detail": null,
                "listing": { "itemSelector": "li.offer", "linkSelector": "a", "titleSelector": "h2", "contentSelector": "p", "nextPageSelector": null },
                "embeddedJsonSelector": null
              }
            }
            """;
        var invalid = $"not json {canary.Value}";
        var openJobs = $$"""{"outcome":"open_page","plan":null,"open_url":"https://{{host}}/jobs-{{canary.Value}}","open_kind":"listing"}""";
        var openOffer = $$"""{"outcome":"open_page","plan":null,"open_url":"https://{{host}}/offer-{{canary.Value}}","open_kind":"offer"}""";
        var noOffers = """{"outcome":"no_offers","plan":null,"open_url":null,"open_kind":null}""";
        // #410: a plan whose item selector misses the listing goes back to the model with a reason, then the valid one.
        var missing = valid.Replace("\"itemSelector\": \"li.offer\"", "\"itemSelector\": \"li.missing\"", StringComparison.Ordinal);
        Assert.NotEqual(valid, missing);
        // #449: the invalid answer gets a correction each time, until the corrections run out.
        var answers = new Queue<string>([valid, .. Enumerable.Repeat(invalid, 1 + BoardSetupAnalyzer.MaxCorrections), openJobs, openOffer, noOffers, missing, valid]);
        var handler = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(answers.Dequeue(), null)),
        };
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        using (var app = BuildHost(langfuse, otlp, handler, pages))
        {
            await app.StartAsync();
            var analyzer = app.Services.GetRequiredService<BoardSetupAnalyzer>();
            var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Other, $"Wish {canary.Value}")]);

            var succeeded = await analyzer.AnalyzeAsync(address, criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);
            var failed = await analyzer.AnalyzeAsync(address, criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);
            var explored = await analyzer.AnalyzeAsync(address, criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);
            var corrected = await analyzer.AnalyzeAsync(address, criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

            // Positive proof first: both calls carried the canary, and both outcomes came back.
            Assert.Null(succeeded.RefusalCode);
            Assert.Equal([BoardSetupWarning.RobotsDisallowsListing], succeeded.Warnings.Select(w => w.Code));
            Assert.Equal(BoardSetupRefusals.SetupFailed, failed.RefusalCode);
            Assert.Equal(BoardSetupRefusals.NoListingFound, explored.RefusalCode);
            Assert.Null(corrected.RefusalCode);
            Assert.Equal(7 + BoardSetupAnalyzer.MaxCorrections, handler.Requests.Count);
            Assert.Contains("li.missing", handler.Requests[^1].Body, StringComparison.Ordinal);
            Assert.All(handler.Requests, r => Assert.Contains(canary.Value, r.Body, StringComparison.Ordinal));

            app.Services.GetRequiredService<TracerProvider>().ForceFlush();
            app.Services.GetRequiredService<LoggerProvider>().ForceFlush();
            Assert.True(
                await otlp.WaitUntilAsync(r => Spans(r, BoardSetupAnalyzer.SpanName).Count() >= 4 && Spans(r, $"chat {Model}").Count() >= 7 + BoardSetupAnalyzer.MaxCorrections),
                "the analyzer's and the chat spans never reached OTLP");
            Assert.True(
                await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Count(s => s.Name == BoardSetupAnalyzer.SpanName) >= 4),
                "the analyzer's spans never reached Langfuse");
            await app.StopAsync();
        }

        var spans = Spans(otlp.Requests, BoardSetupAnalyzer.SpanName).ToList();
        var outcomes = spans.Select(s => s.Attributes[BoardSetupAnalyzer.OutcomeTag]).ToList();
        Assert.Contains("success", outcomes);
        Assert.Contains(BoardSetupRefusals.SetupFailed, outcomes);
        var exploring = Assert.Single(spans, s => s.Attributes[BoardSetupAnalyzer.OutcomeTag] == BoardSetupRefusals.NoListingFound);
        Assert.Equal("2", exploring.Attributes[BoardSetupAnalyzer.RequestedPagesTag]);
        Assert.Equal("4", exploring.Attributes["jobradar.board_setup.pages"]);
        Assert.Contains(spans, s => s.Attributes.TryGetValue("jobradar.board_setup.plan_kind", out var kind) && kind == "HtmlListing");
        var correcting = Assert.Single(spans, s => s.Attributes[BoardSetupAnalyzer.CorrectionsTag] == "1");
        Assert.Equal("success", correcting.Attributes[BoardSetupAnalyzer.OutcomeTag]);
        Assert.Equal("offers", correcting.Attributes[BoardSetupAnalyzer.DryReadTag]);
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task ACanaryInTheAddressPagesUnreadableFeedAndAnswersOfSetupsThatRefuseOrCorrectNeverReachTelemetryOrTheConsole()
    {
        var canary = TelemetryCanary.Create();
        var host = $"{canary.Value.ToLowerInvariant()}.example.test";
        // The test read's live board: a JSON API with offers, and a feed whose unclosed element name is the canary.
        await using var board = new LoopbackHttpServer(request => request.Path switch
        {
            var path when path == $"/api-{canary.Value}" => ServedResponse.Ok(
                $$"""{"items":[{"id":"o1","url":"http://{{host}}/o/{{canary.Value}}","title":"Engineer {{canary.Value}}","content":"{{canary.Value}}"}]}"""),
            var path when path == $"/feed-ok-{canary.Value}" => ServedResponse.Ok($"<rss><channel><item><{canary.Value}>"),
            _ => new ServedResponse(404),
        });
        var origin = $"http://{host}:{board.Port}";
        var address = new Uri($"{origin}/offers-{canary.Value}");
        var validFeed =
            $"<rss><channel><item><guid>{canary.Value}</guid><link>{origin}/o/{canary.Value}</link><title>Engineer {canary.Value}</title></item></channel></rss>";
        var pages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [address.AbsoluteUri] = $"<html><body>Engineer {canary.Value}</body></html>",
            [$"{origin}/feed-bad-{canary.Value}"] = $"<rss><channel><item><{canary.Value}>",
            [$"{origin}/feed-ok-{canary.Value}"] = validFeed,
            [$"{origin}/api-{canary.Value}?page=1"] = $$"""{"items":[{"id":"o1","url":"{{origin}}/o/{{canary.Value}}","title":"Engineer {{canary.Value}}","content":"x"}]}""",
        };
        string FeedPlan(string path) => $$"""
            {
              "outcome": "plan", "open_url": null, "open_kind": null,
              "plan": {
                "method": "Feed", "listingUrlTemplate": "{{origin}}/{{path}}", "paging": { "start": 1, "step": 1, "maxPages": 1 },
                "items": null, "searchOptions": [], "detail": null, "listing": null, "embeddedJsonSelector": null
              }
            }
            """;
        var apiPlan = $$"""
            {
              "outcome": "plan", "open_url": null, "open_kind": null,
              "plan": {
                "method": "JsonApi", "listingUrlTemplate": "{{origin}}/api-{{canary.Value}}?page={page}", "paging": { "start": 1, "step": 1, "maxPages": 1 },
                "items": { "itemsPath": "$.items", "idPath": "$.id", "urlPath": "$.url", "titlePath": "$.title", "contentPath": "$.content" },
                "searchOptions": [], "detail": null, "listing": null, "embeddedJsonSelector": null
              }
            }
            """;
        var invalid = $"not json {canary.Value}";
        var answers = new Queue<string>([
            FeedPlan($"feed-bad-{canary.Value}"), apiPlan,
            FeedPlan($"feed-ok-{canary.Value}"),
            .. Enumerable.Repeat(invalid, 1 + BoardSetupAnalyzer.MaxCorrections)]);
        var handler = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(answers.Dequeue(), null)),
        };
        var resolver = new StrictHostResolver().Map(host, "93.184.216.34");
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        using (var app = BuildHost(langfuse, otlp, handler, pages, services =>
        {
            services.AddSingleton<TelemetryHostResolver>(resolver);
            services.AddSingleton<ISourceConnector>(new RecordingConnector());
            services.AddJobRadarBoardSetupService();
        }))
        {
            await app.StartAsync();
            var service = app.Services.GetRequiredService<IBoardSetupService>();
            var criteria = new SourceCriteria([]);

            var corrected = await service.SetUpAsync(address, criteria, CancellationToken.None);
            var unreadable = await service.SetUpAsync(address, criteria, CancellationToken.None);
            var rejected = await service.SetUpAsync(address, criteria, CancellationToken.None);

            // Positive proof first: the canary reached the model, and each setup ended as planned.
            Assert.Null(corrected.RefusalCode);
            Assert.Contains("could not be read as XML", handler.Requests[1].Body, StringComparison.Ordinal);
            Assert.Equal((BoardSetupPageCodes.TestReadFailed, BoardSetupRefusalDetails.FeedUnreadable), (unreadable.RefusalCode, unreadable.RefusalDetail));
            Assert.Equal((BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.AnswerInvalid), (rejected.RefusalCode, rejected.RefusalDetail));
            Assert.All(handler.Requests, r => Assert.Contains(canary.Value, r.Body, StringComparison.Ordinal));
            Assert.Contains(board.Requests, r => r.Path == $"/feed-ok-{canary.Value}");

            app.Services.GetRequiredService<TracerProvider>().ForceFlush();
            app.Services.GetRequiredService<LoggerProvider>().ForceFlush();
            Assert.True(
                await otlp.WaitUntilAsync(r => Spans(r, BoardSetupService.SpanName).Count() >= 3 && RefusalLogs(r).Count() >= 2),
                "the setup spans and the refusal logs never reached OTLP");
            Assert.True(
                await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Count(s => s.Name == BoardSetupService.SpanName) >= 3),
                "the setup spans never reached Langfuse");
            await app.StopAsync();
        }

        var runs = Spans(otlp.Requests, BoardSetupService.SpanName).ToList();
        Assert.Contains(runs, s => s.Attributes[BoardSetupAnalyzer.OutcomeTag] == "success" && !s.Attributes.ContainsKey(BoardSetupAnalyzer.RefusalReasonTag));
        Assert.Contains(runs, s => s.Attributes.GetValueOrDefault(BoardSetupAnalyzer.RefusalReasonTag) == BoardSetupRefusalDetails.FeedUnreadable
            && s.Attributes[BoardSetupAnalyzer.OutcomeTag] == BoardSetupPageCodes.TestReadFailed);
        Assert.Contains(runs, s => s.Attributes.GetValueOrDefault(BoardSetupAnalyzer.RefusalReasonTag) == BoardSetupRefusalDetails.AnswerInvalid
            && s.Attributes[BoardSetupAnalyzer.OutcomeTag] == BoardSetupRefusals.SetupFailed);
        var logs = RefusalLogs(otlp.Requests).ToList();
        Assert.Contains(logs, l => l.Attributes["RefusalDetail"] == BoardSetupRefusalDetails.FeedUnreadable);
        Assert.Contains(logs, l => l.Attributes["RefusalDetail"] == BoardSetupRefusalDetails.AnswerInvalid);
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    private static IEnumerable<Otlp.LogRecord> RefusalLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.Logs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.Attributes.ContainsKey("RefusalDetail"));

    private static IEnumerable<Otlp.Span> Spans(IEnumerable<OtlpRequest> requests, string name) =>
        Otlp.Spans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == name);

    private static IHost BuildHost(
        OtlpTestReceiver langfuse, OtlpTestReceiver otlp, RecordingHttpHandler handler, IReadOnlyDictionary<string, string> pages,
        Action<IServiceCollection>? configure = null)
    {
        var keys = SyntheticLangfuseKeys.Create("board-setup-canary");
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
            [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
            [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
            [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
            ["Llm:Steps:BoardSetup:Model"] = Model,
            ["Logging:LogLevel:Default"] = "Trace",
        }));
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("board-setup-canary")));
        builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
        // The prompt fetch must not leave the machine: Langfuse answers 500 and the embedded copy is used.
        builder.Services.AddHttpClient("Langfuse").ConfigurePrimaryHttpMessageHandler(() =>
            new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}") });
        // Job boards are not reachable from tests: the analyzer reads synthetic pages through a fake fetcher.
        builder.Services.AddSingleton(provider => new BoardSetupAnalyzer(
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.BoardSetup),
            provider.GetRequiredService<IPromptProvider>(),
            "JobRadarTest/1.0",
            _ => new MapFetcher(pages)));
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    private sealed class MapFetcher(IReadOnlyDictionary<string, string> pages) : IPublicSourceFetcher
    {
        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken) => pages.TryGetValue(uri.AbsoluteUri, out var page)
            ? Task.FromResult(page)
            : throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 404);

        public void Dispose()
        {
        }
    }
}
