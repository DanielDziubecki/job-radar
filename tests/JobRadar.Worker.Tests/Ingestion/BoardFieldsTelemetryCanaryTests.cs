using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The confirmed criteria's descriptions and the model's answer never reach exported spans or logs, nor the console,
/// while the chat span and the board-fields span still arrive (#291 AC8).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class BoardFieldsTelemetryCanaryTests
{
    private const string Model = "test/board-fields";

    [Fact]
    public async Task ACanaryInACriterionDescriptionAndInAValidOrInvalidAnswerNeverReachesTelemetryOrTheConsole()
    {
        var canary = TelemetryCanary.Create();
        var confirmed = new SourceCriteria(
        [
            new SourceCriterion("c1", SourceCriterionKind.Skill, $".NET {canary.Value}"),
            new SourceCriterion("c2", SourceCriterionKind.WorkMode, "Fully remote work"),
        ]);
        var valid = $$"""
            { "fields": [ { "id": "c1", "name": "categories", "value": "net", "covers_fully": true }, { "id": "{{canary.Value}}", "name": "workplaceType", "value": "{{canary.Value}}", "covers_fully": true } ] }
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
            // The DI step's clients, with a synthetic board kind that has search fields (no product kind has any since #366).
            var step = new BoardFieldsStep(host.Services.GetRequiredKeyedService<IChatClient>(LlmSteps.SourceFilter), host.Services.GetRequiredService<IPromptProvider>())
            {
                FieldLookup = _ => ["categories", "workplaceType"],
            };

            var succeeded = await step.AddAsync(confirmed, "SyntheticBoard", CancellationToken.None);
            var failed = await step.AddAsync(confirmed, "SyntheticBoard", CancellationToken.None);

            // Positive proof first: both calls were sent with the canary, and both outcomes came back.
            Assert.True(succeeded.Succeeded);
            Assert.Equal((1, 1), (succeeded.FieldsAdded, succeeded.EntriesIgnored));
            Assert.Equal(BoardFieldsFallbacks.AnswerInvalid, failed.FallbackReason);
            Assert.Equal(2, handler.Requests.Count);
            Assert.All(handler.Requests, r => Assert.Contains(canary.Value, r.Body, StringComparison.Ordinal));

            host.Services.GetRequiredService<TracerProvider>().ForceFlush();
            host.Services.GetRequiredService<LoggerProvider>().ForceFlush();
            Assert.True(
                await otlp.WaitUntilAsync(r => Spans(r, BoardFieldsStep.SpanName).Count() >= 2 && Spans(r, $"chat {Model}").Count() >= 2),
                "the step's and the chat spans never reached OTLP");
            Assert.True(
                await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Count(s => s.Name == BoardFieldsStep.SpanName) >= 2),
                "the step's spans never reached Langfuse");
            await host.StopAsync();
        }

        var spans = Spans(otlp.Requests, BoardFieldsStep.SpanName).ToList();
        var outcomes = spans.Select(s => s.Attributes[BoardFieldsStep.OutcomeTag]).ToList();
        Assert.Contains("success", outcomes);
        Assert.Contains(BoardFieldsFallbacks.AnswerInvalid, outcomes);
        Assert.All(spans, s => Assert.True(s.Attributes.ContainsKey(BoardFieldsStep.CriteriaTag)));
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    private static IEnumerable<Otlp.Span> Spans(IEnumerable<OtlpRequest> requests, string name) =>
        Otlp.Spans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == name);

    private static IHost BuildHost(OtlpTestReceiver langfuse, OtlpTestReceiver otlp, RecordingHttpHandler handler)
    {
        var keys = SyntheticLangfuseKeys.Create("board-fields-canary");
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
        builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("board-fields-canary")));
        builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
        // The prompt fetch must not leave the machine: Langfuse answers 500 and the embedded copy is used.
        builder.Services.AddHttpClient("Langfuse").ConfigurePrimaryHttpMessageHandler(() =>
            new RecordingHttpHandler { Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}") });
        builder.Services.AddJobRadarSourceFilter();
        return builder.Build();
    }
}
