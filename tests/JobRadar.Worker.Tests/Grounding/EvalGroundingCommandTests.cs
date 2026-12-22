using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Grounding;

/// <summary>
/// The worker's <c>eval-grounding</c> command (#142) over the committed synthetic case, with a scripted helper and judge
/// chat client: the printed measures, the gate and its exit codes, the cannot-run refusals, a failing case, the
/// content-free span, logs and stdout, and the Langfuse scores. It captures the process-wide console, so the class runs
/// in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class EvalGroundingCommandTests : IDisposable
{
    // Two claims cite a supplied chunk they share words with; the third cites none.
    private const string FitClaim = """{"text":"Led a Kubernetes migration for a payments team.","section":"fit","citations":["c1"]}""";
    private const string PointClaim = """{"text":"Mention the event-driven invoicing service in .NET.","section":"talking_point","citations":["c2"]}""";
    private const string UncitedClaim = """{"text":"Speaks five languages fluently.","section":"talking_point","citations":[]}""";
    private const string ThreeClaims = "{\"claims\":[" + FitClaim + "," + UncitedClaim + "," + PointClaim + "]}";

    private const string AcOneCaseLine = "case id=synthetic-1 claims=3 kept=2 traceable_before=0.6667 traceable_after=1 relevance_mean=4.5 judge_failed=0";

    private static readonly Dictionary<string, string?> Permissive = new()
    {
        ["GroundingEval:Thresholds:MinTraceableShareBeforeRemoval"] = "0.5",
        ["GroundingEval:Thresholds:MinMeanRelevance"] = "3",
    };

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-eval-grounding-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string SyntheticCasePath => Path.Combine(AppContext.BaseDirectory, "Grounding", "Fixtures", "synthetic-case.json");

    // ---- AC1: one line per case and an overall line, one judge call per kept claim -------------------------------

    [Fact]
    public async Task TheSyntheticCasePrintsItsTraceableSharesAndMeanRelevanceWithOneJudgeCallPerKeptClaim()
    {
        var helper = HelperReplying(ThreeClaims);
        var judge = JudgeReplying("""{"score": 4}""", """{"score": 5}""");

        var run = await RunAsync(SyntheticCasePath, helper, judge);

        Assert.Equal(2, run.Lines.Count);
        Assert.Equal(AcOneCaseLine, run.Lines[0]);
        Assert.StartsWith("overall claims=3 kept=2 traceable_before=0.6667 traceable_after=1 relevance_mean=4.5 judge_failed=0 passed=", run.Lines[1], StringComparison.Ordinal);
        Assert.Single(helper.Calls);
        Assert.Equal(2, judge.Calls.Count);
        Assert.All(judge.Calls, call => Assert.True(call.ProfileData));
        Assert.All(judge.Calls, call => Assert.Equal(JobRadar.Core.Grounding.GroundingEval.JudgePrompt, call.Messages[0].Text));
    }

    // ---- AC2: permissive thresholds pass -----------------------------------------------------------------------

    [Fact]
    public async Task WithThresholdsTheRunMeetsItExitsZeroAndPasses()
    {
        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("""{"score": 4}""", """{"score": 5}"""), Permissive);

        Assert.Equal(0, run.ExitCode);
        Assert.EndsWith(" passed=true", run.Lines[^1], StringComparison.Ordinal);
    }

    // ---- AC3: the default share-before-removal bar of 0.9 fails 0.6667 ---------------------------------------------

    [Fact]
    public async Task WithTheDefaultThresholdsAShareBeforeRemovalOfTwoThirdsExitsTwo()
    {
        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("""{"score": 4}""", """{"score": 5}"""));

        Assert.Equal(2, run.ExitCode);
        Assert.EndsWith(" passed=false", run.Lines[^1], StringComparison.Ordinal);
    }

    // ---- AC4: a low relevance fails even with permissive share thresholds -------------------------------------------

    [Fact]
    public async Task AJudgeScoringEveryClaimOneExitsTwoOnTheRelevanceBar()
    {
        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("""{"score": 1}"""), Permissive);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains(" relevance_mean=1 ", run.Lines[0], StringComparison.Ordinal);
        Assert.EndsWith(" relevance_mean=1 judge_failed=0 passed=false", run.Lines[^1], StringComparison.Ordinal);
    }

    // ---- AC6: an invalid judge reply is left out of the mean and counted ------------------------------------------

    [Fact]
    public async Task AnInvalidJudgeReplyIsLeftOutOfTheMeanAndCountedAsAJudgeFailure()
    {
        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("not json", """{"score": 4}"""), Permissive);

        Assert.EndsWith(" relevance_mean=4 judge_failed=1", run.Lines[0], StringComparison.Ordinal);
        Assert.Equal(0, run.ExitCode);
    }

    [Fact]
    public async Task WhenEveryJudgeReplyIsInvalidTheMeanIsNullAndTheRunExitsTwo()
    {
        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("not json"), Permissive);

        Assert.EndsWith(" relevance_mean=null judge_failed=2", run.Lines[0], StringComparison.Ordinal);
        Assert.EndsWith(" relevance_mean=null judge_failed=2 passed=false", run.Lines[^1], StringComparison.Ordinal);
        Assert.Equal(2, run.ExitCode);
    }

    // ---- AC7: no configured, existing, valid case file means no run and no model call ---------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ACasesPathThatIsNotConfiguredExitsOneWithItsReasonAndNoModelCall(string? casesPath)
    {
        var helper = HelperReplying(ThreeClaims);
        var judge = JudgeReplying("""{"score": 4}""");

        var run = await RunAsync(casesPath, helper, judge);

        AssertCannotRun(run, "cases_path_not_configured", helper, judge);
    }

    [Fact]
    public async Task ACasesFileThatDoesNotExistExitsOneWithItsReasonAndNoModelCall()
    {
        var helper = HelperReplying(ThreeClaims);
        var judge = JudgeReplying("""{"score": 4}""");

        var run = await RunAsync(Path.Combine(_root, "no-such-cases.json"), helper, judge);

        AssertCannotRun(run, "cases_file_not_found", helper, judge);
    }

    [Theory]
    [InlineData("{ this is not valid JSON")]
    [InlineData("""{"cases":[]}""")]
    [InlineData("""{"cases":[{"id":"x","offer_text":"y"}]}""")]
    [InlineData("""{"items":[]}""")]
    public async Task ACasesFileThatIsNotValidCaseJsonExitsOneWithItsReasonAndNoModelCall(string content)
    {
        var path = Path.Combine(_root, "invalid-cases.json");
        File.WriteAllText(path, content);
        var helper = HelperReplying(ThreeClaims);
        var judge = JudgeReplying("""{"score": 4}""");

        var run = await RunAsync(path, helper, judge);

        AssertCannotRun(run, "cases_file_invalid", helper, judge);
    }

    // ---- AC8: a failing case is recorded and the run goes on ------------------------------------------------------

    [Fact]
    public async Task AHelperFailureOnTheFirstCaseRecordsItsExceptionTypeAndTheSecondCaseIsStillEvaluated()
    {
        var path = TwoCases("first-offer-marker", "second-offer-marker");
        var helper = new ScriptedChatClient()
            .On("first-offer-marker", ScriptedAnswer.Throw(new InvalidOperationException("a synthetic failure with private content")))
            .On("second-offer-marker", ScriptedAnswer.Reply(ThreeClaims));
        var judge = JudgeReplying("""{"score": 4}""", """{"score": 5}""");

        var run = await RunAsync(path, helper, judge, Permissive);

        Assert.Equal(3, run.Lines.Count);
        Assert.Equal("case id=case-a claims=0 kept=0 traceable_before=null traceable_after=null relevance_mean=null judge_failed=0 error=InvalidOperationException", run.Lines[0]);
        Assert.Equal("case id=case-b claims=3 kept=2 traceable_before=0.6667 traceable_after=1 relevance_mean=4.5 judge_failed=0", run.Lines[1]);
        Assert.StartsWith("overall claims=3 kept=2 ", run.Lines[2], StringComparison.Ordinal);
        Assert.Equal(2, judge.Calls.Count);
        Assert.All(run.Logs, entry => Assert.DoesNotContain("a synthetic failure with private content", string.Join('\n', entry.AllText()), StringComparison.Ordinal));
        Assert.DoesNotContain("a synthetic failure with private content", run.StandardError, StringComparison.Ordinal);
    }

    // ---- AC9: no case content in stdout, logs, spans or score bodies -----------------------------------------------

    [Fact]
    public async Task ACanaryInTheOfferChunkClaimAndJudgeReplyNeverReachesStdoutLogsSpansOrScores()
    {
        var canary = TelemetryCanary.Create();
        var path = Path.Combine(_root, "canary-cases.json");
        File.WriteAllText(path, new JsonObject
        {
            ["cases"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "canary-case",
                    ["offer_text"] = "A fictional offer for Kubernetes work " + canary.Value,
                    ["chunks"] = new JsonArray
                    {
                        new JsonObject { ["id"] = "c1", ["text"] = "Led the fictional payments team through a Kubernetes migration " + canary.Value },
                    },
                },
            },
        }.ToJsonString());
        var claim = new JsonObject
        {
            ["claims"] = new JsonArray
            {
                new JsonObject { ["text"] = "Led a Kubernetes migration " + canary.Value, ["section"] = "fit", ["citations"] = new JsonArray("c1") },
            },
        }.ToJsonString();
        var judge = JudgeReplying("{\"score\": 4, \"note\": \"" + canary.Value + "\"}");
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var keys = SyntheticLangfuseKeys.Create("eval-grounding-canary");
        var settings = new Dictionary<string, string?>(Permissive)
        {
            [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
            [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
            [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
            [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
            ["Logging:LogLevel:Default"] = "Trace",
        };

        var run = await RunAsync(path, HelperReplying(claim), judge, settings);

        Assert.Equal(0, run.ExitCode);
        Assert.True(await langfuse.WaitUntilAsync(r => EvalSpans(r).Any()), "the grounding-eval span never reached Langfuse");
        Assert.True(await otlp.WaitUntilAsync(r => EvalSpans(r).Any()), "the grounding-eval span never reached OTLP");
        Assert.NotEmpty(langfuse.On("/api/public/scores"));
        Assert.Equal("case id=canary-case claims=1 kept=1 traceable_before=1 traceable_after=1 relevance_mean=4 judge_failed=0", run.Lines[0]);
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(run.Console);
        Assert.All(run.Logs, entry => Assert.DoesNotContain(canary.Value, string.Join('\n', entry.AllText()), StringComparison.Ordinal));
    }

    // ---- AC10: the overall measures become numeric Langfuse scores on the grounding-eval trace ------------------

    [Fact]
    public async Task WithLangfuseKeysTheOverallMeasuresArePostedAsNumericScoresOnTheGroundingEvalTrace()
    {
        await using var langfuse = new OtlpTestReceiver();
        var keys = SyntheticLangfuseKeys.Create("eval-grounding-scores");

        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("""{"score": 4}""", """{"score": 5}"""), WithLangfuse(langfuse, keys));

        Assert.Equal(0, run.ExitCode);
        Assert.True(await langfuse.WaitUntilAsync(r => EvalSpans(r).Any()), "the grounding-eval span never reached Langfuse");
        var span = Assert.Single(EvalSpans(langfuse.Requests));
        var scores = langfuse.On("/api/public/scores");
        Assert.Equal(3, scores.Count);
        Assert.All(scores, s => Assert.Equal(keys.Authorization, s.Headers["Authorization"]));
        var bodies = scores.Select(s => JsonDocument.Parse(s.Body).RootElement).ToList();
        Assert.All(bodies, b => Assert.Equal("NUMERIC", b.GetProperty("dataType").GetString()));
        Assert.All(bodies, b => Assert.Equal(span.TraceId, b.GetProperty("traceId").GetString()));
        var values = bodies.ToDictionary(b => b.GetProperty("name").GetString()!, b => b.GetProperty("value").GetDouble());
        Assert.Equal(3, values.Count);
        Assert.Equal(2d / 3d, values["grounding-traceable-share-before"], 6);
        Assert.Equal(1d, values["grounding-traceable-share-after"]);
        Assert.Equal(4.5d, values["grounding-relevance-mean"]);
    }

    [Fact]
    public async Task WithoutLangfuseKeysNoScoreIsSent()
    {
        await using var langfuse = new OtlpTestReceiver();
        var settings = new Dictionary<string, string?>(Permissive) { [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl };

        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("""{"score": 4}""", """{"score": 5}"""), settings);

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(langfuse.Requests);
    }

    [Fact]
    public async Task AScoresEndpointAnsweringFiveHundredLeavesTheExitCodeUnchanged()
    {
        await using var langfuse = new OtlpTestReceiver((_, path, _) =>
            path == "/api/public/scores" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        var keys = SyntheticLangfuseKeys.Create("eval-grounding-500");

        var run = await RunAsync(SyntheticCasePath, HelperReplying(ThreeClaims), JudgeReplying("""{"score": 4}""", """{"score": 5}"""), WithLangfuse(langfuse, keys));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(3, langfuse.On("/api/public/scores").Count);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("was not sent (500)", StringComparison.Ordinal));
    }

    // ---- arrangement -----------------------------------------------------------------------------------------------

    private static Dictionary<string, string?> WithLangfuse(OtlpTestReceiver langfuse, SyntheticLangfuseKeys keys) => new(Permissive)
    {
        [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
        [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
        [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
    };

    private static IEnumerable<Otlp.Span> EvalSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.Spans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == "grounding-eval");

    private static ScriptedChatClient HelperReplying(string answer) =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

    /// <summary>A judge answering <paramref name="replies"/> in call order; the last one repeats.</summary>
    private static ScriptedChatClient JudgeReplying(params string[] replies)
    {
        var next = 0;
        return new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(replies[Math.Min(Interlocked.Increment(ref next) - 1, replies.Length - 1)]));
    }

    private string TwoCases(string firstMarker, string secondMarker)
    {
        var path = Path.Combine(_root, "two-cases.json");
        JsonObject Case(string id, string marker) => new()
        {
            ["id"] = id,
            ["offer_text"] = "A fictional Kubernetes and .NET offer " + marker,
            ["chunks"] = new JsonArray
            {
                new JsonObject { ["id"] = "c1", ["text"] = "Led the fictional payments team through a Kubernetes migration." },
                new JsonObject { ["id"] = "c2", ["text"] = "Built a fictional event-driven invoicing service in .NET." },
            },
        };
        File.WriteAllText(path, new JsonObject { ["cases"] = new JsonArray(Case("case-a", firstMarker), Case("case-b", secondMarker)) }.ToJsonString());
        return path;
    }

    private static void AssertCannotRun(EvalRun run, string reason, ScriptedChatClient helper, ScriptedChatClient judge)
    {
        Assert.Equal(1, run.ExitCode);
        Assert.Equal(string.Empty, run.StandardOutput);
        var error = Assert.Single(run.Logs, entry => entry.Level == LogLevel.Error);
        Assert.Contains("(" + reason + ")", error.Message, StringComparison.Ordinal);
        Assert.Empty(helper.Calls);
        Assert.Empty(judge.Calls);
    }

    private sealed record EvalRun(int ExitCode, CapturedConsole Console, string StandardOutput, string StandardError, IReadOnlyCollection<CapturedLogEntry> Logs)
    {
        public List<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }

    private static async Task<EvalRun> RunAsync(
        string? casesPath, ScriptedChatClient helper, ScriptedChatClient judge, Dictionary<string, string?>? overrides = null)
    {
        var console = new CapturedConsole();
        var logs = new CollectingLoggerProvider();
        var settings = new Dictionary<string, string?>(overrides ?? [])
        {
            ["GroundingEval:CasesPath"] = casesPath,
        };
        int exitCode;
        try
        {
            exitCode = await WorkerHost.RunAsync(["eval-grounding"], builder =>
            {
                builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
                builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.ApplicationHelper, helper);
                builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.GroundingJudge, judge);
                // The prompt provider must never reach the real Langfuse: the fake answers 500, so the embedded prompts are used.
                builder.Services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new RecordingHttpHandler
                {
                    Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}"),
                });
                builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Information);
            });
        }
        finally
        {
            console.Dispose();
        }

        return new EvalRun(exitCode, console, console.StandardOutput, console.StandardError, logs.Entries);
    }
}
