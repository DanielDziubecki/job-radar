using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The owner's filter text and the model's answer never reach exported spans or logs, nor the console, while the chat
/// span and the parser's span still arrive (#238 AC8).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class SourceFilterTelemetryCanaryTests
{
    private const string Model = "test/source-filter";

    [Fact]
    public async Task ACanaryInTheFilterTextAndInAValidOrInvalidAnswerNeverReachesTelemetryOrTheConsole()
    {
        var canary = TelemetryCanary.Create();
        var filter = $"tylko zdalnie, {canary.Value} na b2b";
        var valid = $$"""
            {
              "criteria": [ { "kind": "WorkMode", "description": "Remote work {{canary.Value}}", "salary": null, "board_field": null } ],
              "unusable": ["{{canary.Value}}"]
            }
            """;
        var invalid = $"not json {canary.Value}";
        var answers = new Queue<string>([valid, invalid]);
        var handler = new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(answers.Dequeue(), null)),
        };
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, handler))
        {
            await host.StartAsync();
            var parser = host.Services.GetRequiredService<SourceFilterParser>();

            var succeeded = await parser.ParseAsync(filter, JustJoinItOfferSource.KindName, AppLanguage.Pl, CancellationToken.None);
            var failed = await parser.ParseAsync(filter, JustJoinItOfferSource.KindName, AppLanguage.Pl, CancellationToken.None);

            // Positive proof first: both calls were sent with the canary, and both outcomes came back.
            Assert.True(succeeded.Succeeded);
            Assert.Equal([canary.Value], succeeded.Unusable);
            Assert.Equal(SourceFilterFailures.AnswerInvalid, failed.FailureReason);
            Assert.Equal(2, handler.Requests.Count);
            Assert.All(handler.Requests, r => Assert.Contains(canary.Value, r.Body, StringComparison.Ordinal));

            host.Services.GetRequiredService<TracerProvider>().ForceFlush();
            host.Services.GetRequiredService<LoggerProvider>().ForceFlush();
            Assert.True(
                await otlp.WaitUntilAsync(r => Spans(r, SourceFilterParser.SpanName).Count() >= 2 && Spans(r, $"chat {Model}").Count() >= 2),
                "the parser's and the chat spans never reached OTLP");
            Assert.True(
                await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Count(s => s.Name == SourceFilterParser.SpanName) >= 2),
                "the parser's spans never reached Langfuse");
            await host.StopAsync();
        }

        var outcomes = Spans(otlp.Requests, SourceFilterParser.SpanName).Select(s => s.Attributes[SourceFilterParser.OutcomeTag]).ToList();
        Assert.Contains("success", outcomes);
        Assert.Contains(SourceFilterFailures.AnswerInvalid, outcomes);
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    private static IEnumerable<Otlp.Span> Spans(IEnumerable<OtlpRequest> requests, string name) =>
        Otlp.Spans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == name);

    private static IHost BuildHost(OtlpTestReceiver langfuse, OtlpTestReceiver otlp, RecordingHttpHandler handler)
    {
        var keys = SyntheticLangfuseKeys.Create("source-filter-canary");
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
            [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
            [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
            [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
            ["Llm:Steps:SourceFilter:Model"] = Model,
            ["Logging:LogLevel:Default"] = "Trace",
        }));
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("source-filter-canary")));
        builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
        // The prompt fetch must not leave the machine: Langfuse answers 500 and the embedded copy is used.
        builder.Services.AddHttpClient("Langfuse").ConfigurePrimaryHttpMessageHandler(() =>
            new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}") });
        builder.Services.AddJobRadarSourceFilter();
        return builder.Build();
    }
}
