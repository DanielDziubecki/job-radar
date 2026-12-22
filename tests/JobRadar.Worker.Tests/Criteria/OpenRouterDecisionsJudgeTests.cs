using System.Diagnostics;
using System.Net;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Criteria;

/// <summary>The criteria judge on OpenRouter's Decisions API in the real worker host, against a recording fake handler (#242).</summary>
[Collection(HostTestsGroup.Name)]
public sealed class OpenRouterDecisionsJudgeTests
{
    private const string PinnedModel = "typesafe/jev-1.14-20261014";
    private const string OfferText = "Senior backend engineer, contract via own company, work from anywhere, C# and ASP.NET Core.";
    private const string B2bDescription = "B2B contract";
    private const string RemoteDescription = "Remote work only";
    private const string DotNetDescription = ".NET development";
    private const string FloorDescription = "At least 180 PLN per hour";

    private static SourceCriteria SampleCriteria(string b2b = B2bDescription, string offerFloor = FloorDescription) => new(
    [
        new SourceCriterion("c1", SourceCriterionKind.Contract, b2b),
        new SourceCriterion("c2", SourceCriterionKind.WorkMode, RemoteDescription),
        new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, offerFloor, new SalaryFloor(187m, "PLN", SalaryPeriod.Hour)),
        new SourceCriterion("c4", SourceCriterionKind.Skill, DotNetDescription),
    ]);

    private static readonly string[] TemplateForbiddenWords = ["B2B", "remote", ".NET", "example", "e.g.", "synonym"];
    private static readonly string[] MeaningForbiddenWords = ["B2B", "remote", ".NET", "example", "e.g.", "such as"];

    private const string ValidAnswers = """
        {
          "answers": {
            "c1": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.91, "fails": 0.04, "unclear": 0.05 } },
            "c2": { "type": "choice", "choice": "unclear", "probabilities": { "meets": 0.3, "fails": 0.2, "unclear": 0.5 } },
            "c4": { "type": "choice", "choice": "fails", "probabilities": { "meets": 0.1, "fails": 0.85, "unclear": 0.05 } }
          },
          "usage": { "cost": 0.00003612 }
        }
        """;

    // ---- AC1: one verdict with probabilities per non-numeric criterion, none for the salary floor, the cost ----

    [Fact]
    public async Task EachNonNumericCriterionGetsOneVerdictWithItsProbabilitiesAndTheSalaryFloorNone()
    {
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, ValidAnswers);

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.Failure);
        Assert.Equal(["c1", "c2", "c4"], result.Verdicts.Select(v => v.CriterionId));
        Assert.All(result.Verdicts, v => Assert.Equal(CriterionVerdictStatus.Answered, v.Status));
        Assert.Equal(
            [CriterionAnswer.Meets, CriterionAnswer.Unclear, CriterionAnswer.Fails],
            result.Verdicts.Select(v => v.Answer!.Value));
        Assert.Equal(new CriterionProbabilities(0.91, 0.04, 0.05), result.Verdicts[0].Probabilities);
        Assert.Equal(new CriterionProbabilities(0.3, 0.2, 0.5), result.Verdicts[1].Probabilities);
        Assert.Equal(new CriterionProbabilities(0.1, 0.85, 0.05), result.Verdicts[2].Probabilities);
        Assert.DoesNotContain(result.Verdicts, v => v.CriterionId == "c3");
        Assert.Equal(0.00003612m, result.Cost);
    }

    // ---- AC2: the request: path, key, pinned model, ZDR, offer only in state, questions ----------------------

    [Fact]
    public async Task TheRequestCarriesThePinnedModelZeroDataRetentionTheOfferOnlyInStateAndOneQuestionPerNonNumericCriterion()
    {
        var key = SyntheticLlmKey.Create("judge");
        await using var host = await JudgeHost.StartAsync(key: key);
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, ValidAnswers);

        await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        var request = Assert.Single(host.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://openrouter.ai/api/alpha/decisions", request.Uri?.AbsoluteUri);
        Assert.Equal($"Bearer {key}", request.Authorization);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(PinnedModel, body.GetProperty("model").GetString());
        var provider = body.GetProperty("provider");
        Assert.True(provider.GetProperty("zdr").GetBoolean());
        Assert.Equal("deny", provider.GetProperty("data_collection").GetString());
        Assert.False(provider.GetProperty("allow_fallbacks").GetBoolean());
        Assert.Equal(OfferText, body.GetProperty("state").GetString());
        var withoutState = request.Body.Replace(JsonSerializer.Serialize(OfferText), "\"\"", StringComparison.Ordinal);
        Assert.DoesNotContain(OfferText, withoutState, StringComparison.Ordinal);

        var questions = body.GetProperty("questions");
        Assert.Equal(["c1", "c2", "c4"], questions.EnumerateObject().Select(q => q.Name));
        Assert.All(questions.EnumerateObject(), q =>
        {
            Assert.Equal("choice", q.Value.GetProperty("type").GetString());
            Assert.Equal(["meets", "fails", "unclear"], q.Value.GetProperty("criteria").EnumerateObject().Select(c => c.Name));
        });
        Assert.Equal(OpenRouterDecisionsJudge.QuestionFor(B2bDescription), questions.GetProperty("c1").GetProperty("instructions").GetString());
        Assert.DoesNotContain(FloorDescription, request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("187", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfiguredBaseUrlKeepsItsHostButUsesTheDecisionsPath()
    {
        await using var host = await JudgeHost.StartAsync(new() { ["Llm:BaseUrl"] = "https://llm.example.test/api/v1" });
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, ValidAnswers);

        await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.Equal("https://llm.example.test/api/alpha/decisions", Assert.Single(host.Handler.Requests).Uri?.AbsoluteUri);
    }

    // ---- AC3: the question is the template with only the description filled in --------------------------------

    [Fact]
    public void AQuestionIsTheTemplateWithOnlyTheCriterionDescriptionFilledIn()
    {
        var question = OpenRouterDecisionsJudge.QuestionFor(B2bDescription);

        Assert.Equal(OpenRouterDecisionsJudge.QuestionTemplate.Replace("{criterion}", B2bDescription, StringComparison.Ordinal), question);
        Assert.Contains(B2bDescription, question, StringComparison.Ordinal);
        Assert.DoesNotContain(RemoteDescription, question, StringComparison.Ordinal);
        Assert.DoesNotContain(OfferText, question, StringComparison.Ordinal);
        Assert.DoesNotContain("{criterion}", question, StringComparison.Ordinal);
    }

    // ---- AC4: the template: one placeholder, judge by meaning, no synonyms or examples -----------------------

    [Fact]
    public void TheTemplateHasOnePlaceholderAnInstructionToJudgeByMeaningAndNoSynonymListOrExamples()
    {
        var template = OpenRouterDecisionsJudge.QuestionTemplate;
        var lines = template.Split('\n');

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(template, @"\{criterion\}"));
        Assert.DoesNotContain(lines, line => line.Replace("{criterion}", string.Empty, StringComparison.Ordinal).Contains('{', StringComparison.Ordinal));
        Assert.Contains("judge by meaning", template, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(lines, line => line.TrimStart().StartsWith('-') || line.TrimStart().StartsWith('*') || line.TrimStart().StartsWith('|'));
        Assert.DoesNotContain(lines, line => System.Text.RegularExpressions.Regex.IsMatch(line.TrimStart(), @"^\d+\."));
        Assert.DoesNotContain(lines, line => line.Contains('=', StringComparison.Ordinal) || line.Contains("->", StringComparison.Ordinal) || line.Contains('→', StringComparison.Ordinal));
        foreach (var word in TemplateForbiddenWords)
        {
            Assert.DoesNotContain(word, template, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheAnswerMeaningsAreShortNeutralSentencesWithNoExamples()
    {
        Assert.Equal(["meets", "fails", "unclear"], OpenRouterDecisionsJudge.AnswerMeanings.Keys);
        Assert.All(OpenRouterDecisionsJudge.AnswerMeanings.Values, meaning =>
        {
            Assert.DoesNotContain('\n', meaning);
            foreach (var word in MeaningForbiddenWords)
            {
                Assert.DoesNotContain(word, meaning, StringComparison.OrdinalIgnoreCase);
            }
        });
    }

    // ---- AC5: a 200 answer with the wrong shape -------------------------------------------------------------

    public static TheoryData<string, string> MalformedAnswers() => new()
    {
        { "not-json", "this is not json" },
        { "no-answers", """{ "usage": { "cost": 0.1 } }""" },
        { "unknown-choice", Answers(("c2", "maybe", 0.3, 0.2, 0.5)) },
        { "probability-above-one", Answers(("c2", "meets", 1.2, 0.2, 0.5)) },
        { "probability-below-zero", Answers(("c2", "meets", 0.3, -0.1, 0.5)) },
        { "missing-criterion", """{ "answers": { "c1": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.9, "fails": 0.05, "unclear": 0.05 } } } }""" },
        { "extra-criterion", Answers(("c2", "meets", 0.9, 0.05, 0.05), ("c9", "meets", 0.9, 0.05, 0.05)) },
        { "missing-probability", """{ "answers": { "c1": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.9, "fails": 0.05 } }, "c2": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.9, "fails": 0.05, "unclear": 0.05 } }, "c4": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.9, "fails": 0.05, "unclear": 0.05 } } } }""" },
    };

    [Theory]
    [MemberData(nameof(MalformedAnswers))]
    public async Task AnAnswerWithAnUnknownShapeIsTheTypedFailureUnknownAnswerShapeWithNoVerdicts(string label, string body)
    {
        Assert.NotEmpty(label);
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, body);

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(CriteriaJudgeFailure.UnknownAnswerShape, result.Failure);
        Assert.Empty(result.Verdicts);
    }

    // ---- AC6: a refusal for one criterion -------------------------------------------------------------------

    [Fact]
    public async Task ARefusedCriterionHasStatusRefusedAndNoVerdictWhileTheOthersKeepTheirs()
    {
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, """
            {
              "answers": {
                "c1": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.91, "fails": 0.04, "unclear": 0.05 } },
                "c2": { "type": "refusal" },
                "c4": { "type": "choice", "choice": "fails", "probabilities": { "meets": 0.1, "fails": 0.85, "unclear": 0.05 } }
              },
              "usage": { "cost": 0.00002 }
            }
            """);

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.True(result.Succeeded);
        var refused = Assert.Single(result.Verdicts, v => v.CriterionId == "c2");
        Assert.Equal(CriterionVerdictStatus.Refused, refused.Status);
        Assert.Null(refused.Answer);
        Assert.Null(refused.Probabilities);
        Assert.Equal(CriterionAnswer.Meets, Assert.Single(result.Verdicts, v => v.CriterionId == "c1").Answer);
        Assert.Equal(CriterionAnswer.Fails, Assert.Single(result.Verdicts, v => v.CriterionId == "c4").Answer);
    }

    // ---- AC7: error status, transport error, timeout ---------------------------------------------------------

    [Theory]
    [InlineData(500)]
    [InlineData(429)]
    public async Task AnErrorStatusIsTheTypedFailureErrorStatusWithTheStatusAndNoResponseText(int status)
    {
        var canary = TelemetryCanary.Create();
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json((HttpStatusCode)status, "{\"error\":{\"message\":\"" + canary.Value + "\"}}");

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.Equal(CriteriaJudgeFailure.ErrorStatus, result.Failure);
        Assert.Equal(status, result.Status);
        Assert.Empty(result.Verdicts);
        Assert.DoesNotContain(canary.Value, result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATransportErrorIsTheTypedFailureUnreachable()
    {
        var canary = TelemetryCanary.Create();
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => throw new HttpRequestException("connection refused " + canary.Value);

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.Equal(CriteriaJudgeFailure.Unreachable, result.Failure);
        Assert.Null(result.Status);
        Assert.Empty(result.Verdicts);
        Assert.DoesNotContain(canary.Value, result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnHttpClientTimeoutTheCallerDidNotRequestIsTheTypedFailureUnreachable()
    {
        await using var host = await JudgeHost.StartAsync();
        // How HttpClient reports its own timeout: a TaskCanceledException the caller's token did not cause.
        host.Handler.Respond = _ => throw new TaskCanceledException("The request timed out.", new TimeoutException());

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.Equal(CriteriaJudgeFailure.Unreachable, result.Failure);
        Assert.Empty(result.Verdicts);
    }

    [Fact]
    public async Task ACancellationTheCallerRequestedIsThrown()
    {
        await using var host = await JudgeHost.StartAsync();
        using var cancellation = new CancellationTokenSource();
        host.Handler.Respond = _ =>
        {
            cancellation.Cancel();
            throw new TaskCanceledException("The operation was canceled.", null, cancellation.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.Judge.JudgeAsync(OfferText, SampleCriteria(), cancellation.Token));
    }

    // ---- AC8: not configured --------------------------------------------------------------------------------

    [Fact]
    public async Task ABlankModelSettingIsNotConfiguredNamingTheSettingAndSendsNothing()
    {
        await using var host = await JudgeHost.StartAsync(new() { ["Llm:Steps:CriteriaJudge:Model"] = " " });

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.Equal(CriteriaJudgeFailure.NotConfigured, result.Failure);
        Assert.Equal("Llm:Steps:CriteriaJudge:Model", result.Setting);
        Assert.Empty(result.Verdicts);
        Assert.Empty(host.Handler.Requests);
    }

    [Fact]
    public async Task AMissingKeyIsNotConfiguredNamingTheKeySettingAndSendsNothing()
    {
        await using var host = await JudgeHost.StartAsync(key: null);

        var result = await host.Judge.JudgeAsync(OfferText, SampleCriteria(), CancellationToken.None);

        Assert.Equal(CriteriaJudgeFailure.NotConfigured, result.Failure);
        Assert.Equal("Llm:ApiKey", result.Setting);
        Assert.Empty(result.Verdicts);
        Assert.Empty(host.Handler.Requests);
    }

    // ---- AC9: over the input limit ------------------------------------------------------------------------

    [Fact]
    public async Task ARequestOverTheInputLimitIsInputTooLargeAndIsNotSent()
    {
        await using var host = await JudgeHost.StartAsync(new() { ["Llm:Limits:CriteriaJudge:MaxInputTokens"] = "2000" });
        var longOffer = string.Concat(Enumerable.Repeat("A long offer paragraph about the role. ", 100));

        var result = await host.Judge.JudgeAsync(longOffer, SampleCriteria(), CancellationToken.None);

        Assert.Equal(CriteriaJudgeFailure.InputTooLarge, result.Failure);
        Assert.Equal("Llm:Limits:CriteriaJudge:MaxInputTokens", result.Setting);
        Assert.Empty(result.Verdicts);
        Assert.Empty(host.Handler.Requests);
    }

    [Fact]
    public async Task TheDefaultInputLimitFitsATypicalOffer()
    {
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, ValidAnswers);
        var typicalOffer = string.Concat(Enumerable.Repeat("Opis stanowiska i wymagania dla zespołu. ", 200));

        var result = await host.Judge.JudgeAsync(typicalOffer, SampleCriteria(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Single(host.Handler.Requests);
    }

    // ---- AC10: nothing to judge -------------------------------------------------------------------------------

    [Fact]
    public async Task ASourceWithOnlyASalaryFloorOrNoCriteriaGetsASuccessWithNoVerdictsAndNoRequest()
    {
        await using var host = await JudgeHost.StartAsync();
        var onlyFloor = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.SalaryFloor, FloorDescription, new SalaryFloor(187m, "PLN", SalaryPeriod.Hour))]);

        var floorResult = await host.Judge.JudgeAsync(OfferText, onlyFloor, CancellationToken.None);
        var emptyResult = await host.Judge.JudgeAsync(OfferText, new SourceCriteria([]), CancellationToken.None);

        Assert.All(new[] { floorResult, emptyResult }, result =>
        {
            Assert.True(result.Succeeded);
            Assert.Empty(result.Verdicts);
            Assert.Equal(0m, result.Cost);
        });
        Assert.Empty(host.Handler.Requests);
    }

    // ---- AC11: the telemetry canary ---------------------------------------------------------------------------

    [Fact]
    public async Task ACanaryInTheOfferACriterionAndTheResponseNeverReachesALogOrASpan()
    {
        var canary = TelemetryCanary.Create();
        var offer = $"Offer text {canary.Value} for a backend role.";
        var criteria = SampleCriteria(b2b: $"B2B contract {canary.Value}");
        var echoed = ValidAnswers.Replace("\"choice\": \"meets\",", $"\"choice\": \"meets\", \"reason\": \"{canary.Value}\",", StringComparison.Ordinal);
        var responses = new Queue<HttpResponseMessage>(
        [
            RecordingHttpHandler.Json(HttpStatusCode.OK, echoed),
            RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"" + canary.Value + "\"}}"),
            RecordingHttpHandler.Json(HttpStatusCode.OK, "{\"answers\": \"" + canary.Value + "\"}"),
        ]);
        await using var host = await JudgeHost.StartAsync();
        host.Handler.Respond = _ => responses.Dequeue();

        var succeeded = await host.Judge.JudgeAsync(offer, criteria, CancellationToken.None);
        var errorStatus = await host.Judge.JudgeAsync(offer, criteria, CancellationToken.None);
        var unknownShape = await host.Judge.JudgeAsync(offer, criteria, CancellationToken.None);

        // Positive proof first: the canary was sent, every outcome came back, and the judge spans arrived.
        Assert.True(succeeded.Succeeded);
        Assert.Equal(CriteriaJudgeFailure.ErrorStatus, errorStatus.Failure);
        Assert.Equal(CriteriaJudgeFailure.UnknownAnswerShape, unknownShape.Failure);
        Assert.All(host.Handler.Requests, r => Assert.Contains(canary.Value, r.Body, StringComparison.Ordinal));
        await host.Spans.WaitForAsync(_ => host.JudgeSpans().Count >= 3);
        var spans = host.JudgeSpans();
        Assert.Equal(3, spans.Count);
        Assert.All(spans, s => Assert.Equal(PinnedModel, s.Tag("gen_ai.request.model")));
        Assert.Contains(spans, s => s.Tag("gen_ai.usage.cost") is not null);
        Assert.Equal(2, spans.Count(s => s.Activity.Status == ActivityStatusCode.Error));
        Assert.Contains(host.Logs.Entries, e => e.Category.StartsWith("JobRadar.Core.Llm", StringComparison.Ordinal));

        host.AssertNowhere(canary.Value);
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static string Answers(params (string Id, string Choice, double Meets, double Fails, double Unclear)[] answers)
    {
        var all = new Dictionary<string, object>
        {
            ["c1"] = new { type = "choice", choice = "meets", probabilities = new { meets = 0.9, fails = 0.05, unclear = 0.05 } },
            ["c4"] = new { type = "choice", choice = "meets", probabilities = new { meets = 0.9, fails = 0.05, unclear = 0.05 } },
        };
        foreach (var (id, choice, meets, fails, unclear) in answers)
        {
            all[id] = new { type = "choice", choice, probabilities = new { meets, fails, unclear } };
        }

        return JsonSerializer.Serialize(new { answers = all, usage = new { cost = 0.00001 } });
    }

    /// <summary>
    /// The real worker host over the shipped appsettings.json (so the pinned model is the shipped one), with telemetry
    /// isolated, logs at Trace, spans in memory, a no-op ingestion job, a fixed key and the recording handler.
    /// </summary>
    private sealed class JudgeHost : IAsyncDisposable
    {
        private const string AnyKey = "<any key>";
        private readonly IHost _host;

        private JudgeHost(IHost host, RecordingHttpHandler handler, CollectingLoggerProvider logs, InMemorySpans spans)
        {
            _host = host;
            Handler = handler;
            Logs = logs;
            Spans = spans;
        }

        public RecordingHttpHandler Handler { get; }

        public CollectingLoggerProvider Logs { get; }

        public InMemorySpans Spans { get; }

        public ICriteriaJudge Judge => _host.Services.GetRequiredService<ICriteriaJudge>();

        public static async Task<JudgeHost> StartAsync(Dictionary<string, string?>? overrides = null, string? key = AnyKey)
        {
            var settings = new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace" };
            foreach (var (name, value) in overrides ?? [])
            {
                settings[name] = value;
            }

            var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
            var handler = new RecordingHttpHandler();
            var logs = new CollectingLoggerProvider();
            var spans = new InMemorySpans();
            builder.Services.AddSingleton<IIngestionJob>(new NoOpIngestionJob());
            IsolateIngestionOptions(builder.Services);
            builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(key == AnyKey ? SyntheticLlmKey.Create("judge") : key));
            builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace)
                .AddFilter<CollectingLoggerProvider>(null, LogLevel.Trace);
            spans.AttachTo(builder.Services);

            var host = builder.Build();
            await host.StartAsync();
            return new JudgeHost(host, handler, logs, spans);
        }

        public List<CapturedSpan> JudgeSpans() =>
            Spans.Spans.Where(s => s.Activity.Source.Name == "JobRadar" && s.Tag("gen_ai.operation.name") == "decisions").ToList();

        public void AssertNowhere(string forbidden)
        {
            Assert.All(Logs.Entries, entry => Assert.All(entry.AllText(), text => Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal)));
            foreach (var span in Spans.Spans)
            {
                var texts = new List<string> { span.Activity.DisplayName, span.Activity.StatusDescription ?? string.Empty };
                texts.AddRange(span.Activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
                foreach (var activityEvent in span.Activity.Events)
                {
                    texts.Add(activityEvent.Name);
                    texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
                }

                Assert.All(texts, text => Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal));
            }
        }

        private static void IsolateIngestionOptions(IServiceCollection services)
        {
            var bindings = services
                .Where(d => d.ServiceType == typeof(IConfigureOptions<IngestionOptions>)
                    || d.ServiceType == typeof(IOptionsChangeTokenSource<IngestionOptions>))
                .ToList();
            foreach (var binding in bindings)
            {
                services.Remove(binding);
            }

            services.Configure<IngestionOptions>(options =>
            {
                options.UserAgent = "JobRadar-tests/0.1";
                options.Sources.Clear();
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private sealed class NoOpIngestionJob : IIngestionJob
    {
        public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new IngestionRunSummary([]));
    }
}
