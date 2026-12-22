using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
using JobRadar.Worker.Evals;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Evals;

/// <summary>
/// The worker's <c>eval ranking</c> command (#121) over a synthetic temp dataset, a fictional profile file, a temp
/// eval config and scripted screening, ranking and embedding clients: gate and baseline metrics, per-stage call counts,
/// overrides that reach only their stage, the profile-data marker, refusals and the content-free report. No database.
/// It writes its report to the process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class EvalRankingCommandTests : IDisposable
{
    private const string ProfileMarker = "Zephyrine";

    private static readonly float[] Near = [1f, 0f, 0f];

    private static readonly float[] Far = [0f, 1f, 0f];

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-eval-ranking-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- AC1, AC2: a passing gate run's hand-computed metrics and per-stage calls ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AGateRunWritesTheHandComputedMetricsAndRunsEachStageOnlyOnWhatTheLastOneKept()
    {
        // hf-up fails the COBOL deal-breaker; nine pass. Top N = 7 cuts pf-up and pf-down (far from the profile).
        // Screening rejects sc-up and sc-down. ok-down-2 never gets a valid score (2 attempts). Scored: three 👍 and
        // ok-down-1, so precision@5 = 3/4.
        var dataset = NewDataset(
            Case("hf-up", up: true, skills: ["COBOL"]),
            Case("pf-up", up: true), Case("pf-down", up: false),
            Case("sc-up", up: true), Case("sc-down", up: false),
            Case("ok-up-1", up: true), Case("ok-up-2", up: true), Case("ok-up-3", up: true),
            Case("ok-down-1", up: false), Case("ok-down-2", up: false));
        var embeddings = Embeddings(near: ["sc-up", "sc-down", "ok-up-1", "ok-up-2", "ok-up-3", "ok-down-1", "ok-down-2"], far: ["pf-up", "pf-down"])
            .WithCostPerCall(0.0001);
        var screening = new RecordingChatClient((messages, _) =>
            UserText(messages).Contains("sc-up", StringComparison.Ordinal) || UserText(messages).Contains("sc-down", StringComparison.Ordinal)
                ? ScriptedAnswer.Reply(Fit("reject"), 0.001)
                : ScriptedAnswer.Reply(Fit("maybe"), 0.001));
        var ranking = new ScriptedChatClient()
            .On("ok-up-1", ScriptedAnswer.Reply(Score(90), 0.01))
            .On("ok-up-2", ScriptedAnswer.Reply(Score(85), 0.01))
            .On("ok-up-3", ScriptedAnswer.Reply(Score(80), 0.01))
            .On("ok-down-1", ScriptedAnswer.Reply(Score(70)))
            .On("ok-down-2", ScriptedAnswer.Reply("not json", 0.01));
        var outFile = OutFile();
        var config = Config(topN: 7);

        var run = await RunAsync(Args(dataset, outFile), screening, ranking, embeddings, config);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("status=passed", run.Lines[^1]);
        using var metrics = Metrics(outFile);
        var root = metrics.RootElement;
        Assert.Equal("gate", root.GetProperty("mode").GetString());
        Assert.Equal(10, root.GetProperty("cases").GetInt32());
        Assert.Equal(0.75m, root.GetProperty("precisionAt5").GetDecimal());
        Assert.Equal(3, root.GetProperty("thumbsUpInTop5").GetInt32());
        Assert.Equal(1, root.GetProperty("thumbsUpCutByHardFilter").GetInt32());
        Assert.Equal(1, root.GetProperty("thumbsUpCutByPrefilter").GetInt32());
        Assert.Equal(1, root.GetProperty("thumbsUpCutByScreening").GetInt32());
        Assert.Equal(4, root.GetProperty("scored").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        // 2 embedding calls × 0.0001 + 7 screening × 0.001 + ranking 3 × 0.01 + 2 failed attempts × 0.01.
        Assert.Equal(0.0572m, root.GetProperty("costUsd").GetDecimal());
        Assert.Equal(1, root.GetProperty("callsWithoutReportedCost").GetInt32());
        var pinned = EvalConfig.Load();
        Assert.Equal(pinned.Models.Extraction, root.GetProperty("models").GetProperty("extraction").GetString());
        Assert.Equal(pinned.Models.Screening, root.GetProperty("models").GetProperty("screening").GetString());
        Assert.Equal(pinned.Models.Ranking, root.GetProperty("models").GetProperty("ranking").GetString());
        Assert.Equal(pinned.Models.Embeddings, root.GetProperty("models").GetProperty("embeddings").GetString());
        Assert.Equal(7, root.GetProperty("prefilterTopN").GetInt32());
        Assert.Equal(0.6m, root.GetProperty("threshold").GetDecimal());
        Assert.True(root.GetProperty("passed").GetBoolean());

        // Only the seven kept offers are screened, once each; only the five non-rejected reach ranking.
        Assert.Equal(7, screening.Calls.Length);
        Assert.DoesNotContain(screening.Calls, c => UserText(c.Messages).Contains("pf-", StringComparison.Ordinal) || UserText(c.Messages).Contains("hf-up", StringComparison.Ordinal));
        Assert.Equal(6, ranking.Calls.Count);
        Assert.Empty(ranking.CallsFor("sc-"));
        Assert.Empty(ranking.CallsFor("pf-"));
        Assert.Equal(2, ranking.CallsFor("ok-down-2").Count);
        // The hard filter runs before embedding: the cut offer is never embedded.
        Assert.Empty(embeddings.InputsFor("hf-up"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheGateRunsThePrefilterAndScreeningFromTheEvalConfigWhateverAppsettingsSays()
    {
        var dataset = NewDataset(Case("ok-up-1", up: true), Case("ok-up-2", up: true), Case("pf-down", up: false));
        var embeddings = Embeddings(near: ["ok-up-1", "ok-up-2"], far: ["pf-down"]);
        var screening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));

        var run = await RunAsync(Args(dataset, OutFile()), screening, ranking, embeddings, Config(topN: 2), builder =>
            builder.Configuration["Ranking:Cascade:Enabled"] = "false");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(2, screening.Calls.Length);
        Assert.Equal(2, ranking.Calls.Count);
        Assert.Empty(ranking.CallsFor("pf-down"));
    }

    [Theory]
    [InlineData(null, 16)]
    [InlineData("2", 2)]
    [Trait("Category", "Integration")]
    public async Task GateCountsAnUnpricedOfferEmbeddingRequestEvenWhenAnotherReportsCost(string? batchSetting, int batchSize)
    {
        var dataset = NewDataset(Enumerable.Range(0, batchSize + 1).Select(i => Case($"offer-{i:D2}", up: true)).ToArray());
        var handler = new RecordingHttpHandler
        {
            Respond = request =>
            {
                using var body = JsonDocument.Parse(request.Body);
                var inputs = body.RootElement.GetProperty("input");
                // The profile and the first offer batch are priced; the last offer batch has no reported cost.
                var cost = request.Body.Contains(ProfileMarker, StringComparison.Ordinal) || inputs.GetArrayLength() > 1
                    ? """, "usage": {"prompt_tokens":12,"total_tokens":12,"cost":0.01}"""
                    : string.Empty;
                var vectors = string.Join(',', Enumerable.Range(0, inputs.GetArrayLength())
                    .Select(i => $$"""{"object":"embedding","index":{{i}},"embedding":[1,0,0]}"""));
                return RecordingHttpHandler.Json(HttpStatusCode.OK, $$"""{"object":"list","model":"fake/embed","data":[{{vectors}}]{{cost}}}""");
            },
        };
        var outFile = OutFile();
        using var console = new CapturedConsole();

        var exitCode = await WorkerHost.RunAsync(Args(dataset, outFile), builder =>
        {
            builder.Configuration[LlmLimits.EmbeddingMaxBatchSizeSetting] = batchSetting;
            builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("ranking-batch-cost")));
            builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Screening,
                new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe"), 0.001)));
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking,
                new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90), 0.02)));
        }, Config(topN: 1));

        Assert.Equal(0, exitCode);
        Assert.Equal(3, handler.Requests.Count);
        using var metrics = Metrics(outFile);
        Assert.Equal(0.041m, metrics.RootElement.GetProperty("costUsd").GetDecimal());
        Assert.Equal(1, metrics.RootElement.GetProperty("callsWithoutReportedCost").GetInt32());
    }

    [Theory]
    [InlineData("0.45", 0, true, "status=passed")]
    [InlineData("0.55", 1, false, "status=below_threshold")]
    [Trait("Category", "Integration")]
    public async Task ConfiguredThresholdDeterminesWhetherTheSamePrecisionPasses(string configuredThreshold, int expectedExit, bool expectedPassed, string expectedStatus)
    {
        var dataset = NewDataset(Case("offer-up", up: true), Case("offer-down", up: false));
        var embeddings = Embeddings(near: ["offer-up", "offer-down"], far: []);
        var screening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));
        var outFile = OutFile();
        var threshold = decimal.Parse(configuredThreshold, System.Globalization.CultureInfo.InvariantCulture);

        var run = await RunAsync(Args(dataset, outFile), screening, ranking, embeddings, Config(topN: 2, threshold: threshold));

        Assert.Equal(expectedExit, run.ExitCode);
        Assert.Equal(expectedStatus, run.Lines[^1]);
        using var metrics = Metrics(outFile);
        Assert.Equal(0.5m, metrics.RootElement.GetProperty("precisionAt5").GetDecimal());
        Assert.Equal(threshold, metrics.RootElement.GetProperty("threshold").GetDecimal());
        Assert.Equal(expectedPassed, metrics.RootElement.GetProperty("passed").GetBoolean());
    }

    // ---- AC3: a prefilter that cuts the best offers fails the gate while the baseline passes --------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APrefilterThatCutsTheThumbsUpOffersFailsTheGateWhileTheBaselinePasses()
    {
        var dataset = NewDataset(
            Case("best-up-1", up: true), Case("best-up-2", up: true), Case("best-up-3", up: true), Case("best-up-4", up: true),
            Case("near-down-1", up: false), Case("near-down-2", up: false), Case("near-down-3", up: false));
        var config = Config(topN: 3);

        var gateEmbeddings = Embeddings(near: ["near-down-1", "near-down-2", "near-down-3"], far: ["best-up-1", "best-up-2", "best-up-3", "best-up-4"]);
        var gateScreening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var gateRanking = StrongClient();
        var gateOut = OutFile();
        var gate = await RunAsync(Args(dataset, gateOut), gateScreening, gateRanking, gateEmbeddings, config);

        var baseEmbeddings = Embeddings(near: [], far: []);
        var baseScreening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var baseRanking = StrongClient();
        var baseOut = OutFile();
        var baseline = await RunAsync([.. Args(dataset, baseOut), "--baseline"], baseScreening, baseRanking, baseEmbeddings, config);

        Assert.Equal(1, gate.ExitCode);
        Assert.Equal("status=below_threshold", gate.Lines[^1]);
        using (var metrics = Metrics(gateOut))
        {
            Assert.Equal(4, metrics.RootElement.GetProperty("thumbsUpCutByPrefilter").GetInt32());
            Assert.True(metrics.RootElement.GetProperty("precisionAt5").GetDecimal() < 0.6m);
            Assert.False(metrics.RootElement.GetProperty("passed").GetBoolean());
        }

        Assert.Equal(0, baseline.ExitCode);
        Assert.Equal("status=baseline", baseline.Lines[^1]);
        Assert.Empty(baseEmbeddings.Calls);
        Assert.Empty(baseScreening.Calls);
        Assert.Equal(7, baseRanking.Calls.Count);
        using (var metrics = Metrics(baseOut))
        {
            Assert.Equal("baseline", metrics.RootElement.GetProperty("mode").GetString());
            Assert.Equal(0.8m, metrics.RootElement.GetProperty("precisionAt5").GetDecimal());
            Assert.Equal(JsonValueKind.Null, metrics.RootElement.GetProperty("passed").ValueKind);
        }

        static ScriptedChatClient StrongClient() => new ScriptedChatClient()
            .Respond(user => ScriptedAnswer.Reply(Score(user.Contains("best-up", StringComparison.Ordinal) ? 95 : 10)));
    }

    // ---- AC4: screening overrides change which offers are screened out, other stages stay pinned ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScreeningPromptOverrideChangesWhichOffersAreScreenedOutAndLeavesTheOtherStagesPinned()
    {
        var promptFile = Path.Combine(_root, "strict-screening.md");
        await File.WriteAllTextAsync(promptFile, "Synthetic strict screening prompt.");

        var pinnedRun = await ScreeningOverrideRunAsync([]);
        var overriddenRun = await ScreeningOverrideRunAsync(["--screening-prompt", promptFile]);

        Assert.Equal(0, pinnedRun.Metrics.GetProperty("thumbsUpCutByScreening").GetInt32());
        Assert.Equal(1, overriddenRun.Metrics.GetProperty("thumbsUpCutByScreening").GetInt32());
        Assert.NotEmpty(pinnedRun.Ranking.CallsFor("screen-a"));
        Assert.Empty(pinnedRun.Ranking.CallsFor("screen-b"));
        Assert.Empty(overriddenRun.Ranking.CallsFor("screen-a"));
        Assert.NotEmpty(overriddenRun.Ranking.CallsFor("screen-b"));
        var pinnedModel = EvalConfig.Load().Models.Screening;
        Assert.All(overriddenRun.Screening.Calls, c =>
        {
            Assert.Equal(pinnedModel, c.Options?.ModelId);
            Assert.Equal("Synthetic strict screening prompt.", SystemText(c.Messages));
        });
        AssertRankingAndEmbeddingPinned(overriddenRun);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScreeningModelOverrideChangesWhichOffersAreScreenedOutAndLeavesTheOtherStagesPinned()
    {
        var pinnedRun = await ScreeningOverrideRunAsync([]);
        var overriddenRun = await ScreeningOverrideRunAsync(["--screening-model", "vendor-x/screen-2"]);

        Assert.Equal(0, pinnedRun.Metrics.GetProperty("thumbsUpCutByScreening").GetInt32());
        Assert.Equal(1, overriddenRun.Metrics.GetProperty("thumbsUpCutByScreening").GetInt32());
        Assert.Empty(overriddenRun.Ranking.CallsFor("screen-a"));
        Assert.NotEmpty(overriddenRun.Ranking.CallsFor("screen-b"));
        Assert.All(overriddenRun.Screening.Calls, c =>
        {
            Assert.Equal("vendor-x/screen-2", c.Options?.ModelId);
            Assert.Equal(OfferScreen.SystemPrompt, SystemText(c.Messages));
        });
        Assert.Equal("vendor-x/screen-2", overriddenRun.Metrics.GetProperty("models").GetProperty("screening").GetString());
        AssertRankingAndEmbeddingPinned(overriddenRun);
    }

    // ---- AC5: the embedding override reaches offers and profile only -------------------------------------------------

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [Trait("Category", "Integration")]
    public async Task AnEmbeddingModelOverrideReachesOffersAndProfileEvenWhenAllOffersFit(int topN)
    {
        var dataset = NewDataset(Case("ok-up-1", up: true), Case("ok-up-2", up: true), Case("pf-down", up: false));
        var embeddings = Embeddings(near: ["ok-up-1", "ok-up-2"], far: ["pf-down"]);
        var screening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));
        var outFile = OutFile();

        var run = await RunAsync([.. Args(dataset, outFile), "--embedding-model", "vendor-x/embed-1"], screening, ranking, embeddings, Config(topN));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(Math.Min(3, topN), ranking.Calls.Count);
        var pinned = EvalConfig.Load();
        Assert.NotEmpty(embeddings.InputsFor(ProfileMarker));
        Assert.NotEmpty(embeddings.InputsFor("ok-up-1"));
        Assert.All(embeddings.Calls, c => Assert.Equal("vendor-x/embed-1", Assert.IsType<EmbeddingGenerationOptions>(c.Options).ModelId));
        Assert.All(screening.Calls, c =>
        {
            Assert.Equal(pinned.Models.Screening, c.Options?.ModelId);
            Assert.Equal(OfferScreen.SystemPrompt, SystemText(c.Messages));
            Assert.EndsWith(RankingJob.PayloadEnd, UserText(c.Messages), StringComparison.Ordinal);
            Assert.DoesNotContain(RankingJob.ReasonLanguageStart, UserText(c.Messages), StringComparison.Ordinal);
        });
        Assert.All(ranking.Calls, c =>
        {
            Assert.Equal(pinned.Models.Ranking, c.Options?.ModelId);
            Assert.Equal(RankingJob.SystemPrompt, SystemText(c.Messages));
            Assert.EndsWith(
                $"{RankingJob.PayloadEnd}\n{RankingJob.ReasonLanguageStart}\nEnglish\n{RankingJob.ReasonLanguageEnd}", UserText(c.Messages), StringComparison.Ordinal);
        });
        using var metrics = Metrics(outFile);
        Assert.Equal("vendor-x/embed-1", metrics.RootElement.GetProperty("models").GetProperty("embeddings").GetString());
    }

    // ---- AC6: ranking overrides reach only the ranking calls ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARankingModelOverrideReachesOnlyTheRankingCalls()
    {
        var run = await OverrideRunAsync(["--ranking-model", "vendor-x/rank-2"]);

        var pinned = EvalConfig.Load();
        Assert.All(run.Ranking.Calls, c =>
        {
            Assert.Equal("vendor-x/rank-2", c.Options?.ModelId);
            Assert.Equal(RankingJob.SystemPrompt, SystemText(c.Messages));
        });
        Assert.All(run.Screening.Calls, c =>
        {
            Assert.Equal(pinned.Models.Screening, c.Options?.ModelId);
            Assert.Equal(OfferScreen.SystemPrompt, SystemText(c.Messages));
        });
        Assert.All(run.Embeddings.Calls, c => Assert.Equal(pinned.Models.Embeddings, Assert.IsType<EmbeddingGenerationOptions>(c.Options).ModelId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARankingPromptOverrideBecomesOnlyTheRankingCallsSystemMessage()
    {
        var promptFile = Path.Combine(_root, "ranking-override.md");
        await File.WriteAllTextAsync(promptFile, "Synthetic ranking prompt.");

        var run = await OverrideRunAsync(["--ranking-prompt", promptFile]);

        var pinned = EvalConfig.Load();
        Assert.All(run.Ranking.Calls, c =>
        {
            Assert.Equal(pinned.Models.Ranking, c.Options?.ModelId);
            Assert.Equal("Synthetic ranking prompt.", SystemText(c.Messages));
        });
        Assert.All(run.Screening.Calls, c =>
        {
            Assert.Equal(pinned.Models.Screening, c.Options?.ModelId);
            Assert.Equal(OfferScreen.SystemPrompt, SystemText(c.Messages));
        });
        Assert.All(run.Embeddings.Calls, c => Assert.Equal(pinned.Models.Embeddings, Assert.IsType<EmbeddingGenerationOptions>(c.Options).ModelId));
    }

    // ---- AC7: every profile-carrying call carries the marker; the real clients send ZDR and deny -----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EveryScreeningRankingAndProfileEmbeddingCallCarriesTheProfileDataMarker()
    {
        var run = await OverrideRunAsync([]);

        Assert.NotEmpty(run.Screening.Calls);
        Assert.NotEmpty(run.Ranking.Calls);
        Assert.All(run.Screening.Calls, c => Assert.True(c.ProfileData));
        Assert.All(run.Ranking.Calls, c => Assert.True(c.ProfileData));
        var profileCall = Assert.Single(run.Embeddings.Calls, c => c.Inputs.Any(i => i.Contains(ProfileMarker, StringComparison.Ordinal)));
        Assert.True(profileCall.ProfileData);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRealOpenRouterClientsSendZdrAndDenyDataCollectionOnEveryProfileCarryingRequest()
    {
        var dataset = NewDataset(Case("ok-up-1", up: true), Case("ok-up-2", up: true), Case("pf-down", up: false));
        var handler = new RecordingHttpHandler();
        handler.Respond = request =>
        {
            if (request.Uri?.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal) != true)
            {
                return RecordingHttpHandler.DefaultResponse(request);
            }

            // One vector per input, so the eval's count check holds for a batch.
            var count = JsonDocument.Parse(request.Body).RootElement.GetProperty("input").GetArrayLength();
            var data = string.Join(',', Enumerable.Range(0, count).Select(i => $"{{\"object\":\"embedding\",\"index\":{i},\"embedding\":[0.25,-0.5,{i + 1}]}}"));
            return RecordingHttpHandler.Json(HttpStatusCode.OK, "{\"object\":\"list\",\"model\":\"fake/embed\",\"data\":[" + data + "]}");
        };
        var outFile = OutFile();
        using var console = new CapturedConsole();

        var exitCode = await WorkerHost.RunAsync(Args(dataset, outFile), builder =>
        {
            builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("eval-ranking")));
            builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
        }, Config(topN: 2));

        Assert.NotEqual(3, exitCode);
        Assert.True(File.Exists(outFile));
        var chats = handler.Requests.Where(r => r.Uri?.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) == true).ToList();
        Assert.NotEmpty(chats);
        var profileEmbedding = Assert.Single(handler.Requests, r => r.Uri?.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal) == true
            && r.Body.Contains(ProfileMarker, StringComparison.Ordinal));
        foreach (var request in chats.Append(profileEmbedding))
        {
            var provider = JsonDocument.Parse(request.Body).RootElement.GetProperty("provider");
            Assert.True(provider.GetProperty("zdr").GetBoolean());
            Assert.Equal("deny", provider.GetProperty("data_collection").GetString());
        }
    }

    // ---- AC8: refusals before any host or call -------------------------------------------------------------------------

    public static TheoryData<string, string> InvalidInvocations() => new()
    {
        { "no-dataset", "bad_arguments" },
        { "no-profile", "bad_arguments" },
        { "no-out", "bad_arguments" },
        { "unknown-flag", "bad_arguments" },
        { "repeated-flag", "bad_arguments" },
        { "repeated-baseline", "bad_arguments" },
        { "host-setting", "bad_arguments" },
        { "invalid-ranking-model", "invalid_model" },
        { "invalid-screening-model", "invalid_model" },
        { "invalid-embedding-model", "invalid_model" },
        { "missing-ranking-prompt", "prompt_missing" },
        { "missing-screening-prompt", "prompt_missing" },
        { "missing-profile", "profile_missing" },
        { "rejected-profile", "profile_invalid" },
        { "missing-dataset", "dataset_missing" },
        { "empty-dataset", "dataset_empty" },
        { "malformed-line", "dataset_invalid" },
        { "bad-label", "dataset_invalid" },
        { "duplicate-id", "dataset_invalid" },
        { "top-n-zero", "config_invalid" },
        { "top-n-too-large", "config_invalid" },
        { "cascade-disabled", "config_invalid" },
        { "threshold-above-one", "config_invalid" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(InvalidInvocations))]
    public async Task AnInvalidInvocationIsRefusedBeforeAnyHostWithoutACallOrAnOutFile(string scenario, string reason)
    {
        var dataset = NewDataset(Case("ok-up-1", up: true));
        var profile = ProfileFile();
        var outFile = OutFile();
        var config = Config(topN: 1);
        string[] args = scenario switch
        {
            "no-dataset" => ["eval", "ranking", "--profile", profile, "--out", outFile],
            "no-profile" => ["eval", "ranking", "--dataset", dataset, "--out", outFile],
            "no-out" => ["eval", "ranking", "--dataset", dataset, "--profile", profile],
            "unknown-flag" => [.. Args(dataset, outFile, profile), "--verbose"],
            "repeated-flag" => [.. Args(dataset, outFile, profile), "--dataset", dataset],
            "repeated-baseline" => [.. Args(dataset, outFile, profile), "--baseline", "--baseline"],
            "host-setting" => [.. Args(dataset, outFile, profile), "--Llm:BaseUrl=https://evil.example/api/v1"],
            "invalid-ranking-model" => [.. Args(dataset, outFile, profile), "--ranking-model", "x/../y"],
            "invalid-screening-model" => [.. Args(dataset, outFile, profile), "--screening-model", "Vendor/model"],
            "invalid-embedding-model" => [.. Args(dataset, outFile, profile), "--embedding-model", "https://evil.example/api/v1"],
            "missing-ranking-prompt" => [.. Args(dataset, outFile, profile), "--ranking-prompt", Path.Combine(_root, "none.md")],
            "missing-screening-prompt" => [.. Args(dataset, outFile, profile), "--screening-prompt", Path.Combine(_root, "none.md")],
            "missing-profile" => Args(dataset, outFile, Path.Combine(_root, "no-profile.md")),
            "rejected-profile" => Args(dataset, outFile, ProfileFile("## Unknown heading\n- nothing\n")),
            "missing-dataset" => Args(Path.Combine(_root, "no-such-dir"), outFile, profile),
            "empty-dataset" => Args(Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName, outFile, profile),
            "malformed-line" => Args(RawDataset("{not json"), outFile, profile),
            "bad-label" => Args(RawDataset(Case("x-1", up: true).ToJsonString().Replace("\"up\"", "\"maybe\"", StringComparison.Ordinal)), outFile, profile),
            "duplicate-id" => Args(NewDataset(Case("ok-up-1", up: true), Case("ok-up-1", up: false)), outFile, profile),
            _ => Args(dataset, outFile, profile),
        };
        config = scenario switch
        {
            "top-n-zero" => Config(topN: 0),
            "top-n-too-large" => Config(topN: EvalConfig.MaxPrefilterTopN + 1),
            "cascade-disabled" => Config(topN: 1, cascade: false),
            "threshold-above-one" => Config(topN: 1, threshold: 1.5m),
            _ => config,
        };
        var embeddings = Embeddings(near: ["ok-up-1"], far: []);
        var screening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));
        var hookCalled = false;

        var run = await RunAsync(args, screening, ranking, embeddings, config, _ => hookCalled = true);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=" + reason], run.Lines);
        Assert.False(hookCalled);
        Assert.Empty(screening.Calls);
        Assert.Empty(ranking.Calls);
        Assert.Empty(embeddings.Calls);
        Assert.False(File.Exists(outFile));
    }

    // ---- AC9: no canary on any sink, on pass, baseline and operational failure ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoProfileOfferOrAnswerTextReachesStdoutStderrLogsOrTheMetricsFile()
    {
        var canary = TelemetryCanary.Create();
        var profile = ProfileFile(ProfileText(canary.Value));
        var dataset = NewDataset(
            Case("ok-up-1", up: true, extra: canary.Value), Case("ok-up-2", up: true, extra: canary.Value), Case("pf-down", up: false, extra: canary.Value));
        var answer = new JsonObject { ["score"] = 90, ["reason"] = "Reason " + canary.Value, ["gaps"] = new JsonArray(canary.Value) }.ToJsonString();
        var config = Config(topN: 2);

        (RecordingChatClient Screening, ScriptedChatClient Ranking, ScriptedEmbeddingGenerator Embeddings) Clients(bool fail) =>
        (
            new RecordingChatClient((_, _) => ScriptedAnswer.Reply("{\"fit\":\"maybe\",\"note\":\"" + canary.Value + "\"}")),
            fail
                ? new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmNotConfiguredException(LlmOptions.ApiKeySetting, "is missing")))
                : new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer)),
            Embeddings(near: ["ok-up-1", "ok-up-2"], far: ["pf-down"]));

        var passOut = OutFile();
        var passClients = Clients(fail: false);
        var pass = await RunAsync(Args(dataset, passOut, profile), passClients.Screening, passClients.Ranking, passClients.Embeddings, config);
        var baseOut = OutFile();
        var baseClients = Clients(fail: false);
        var baseline = await RunAsync([.. Args(dataset, baseOut, profile), "--baseline"], baseClients.Screening, baseClients.Ranking, baseClients.Embeddings, config);
        var failOut = OutFile();
        var failClients = Clients(fail: true);
        var failed = await RunAsync(Args(dataset, failOut, profile), failClients.Screening, failClients.Ranking, failClients.Embeddings, config);

        Assert.Equal(0, pass.ExitCode);
        Assert.Equal(0, baseline.ExitCode);
        Assert.Equal(3, failed.ExitCode);
        Assert.Equal("status=failed", failed.Lines[^1]);
        Assert.Contains(passClients.Ranking.Calls, c => UserText(c.Messages).Contains(canary.Value, StringComparison.Ordinal));
        foreach (var run in new[] { pass, baseline, failed })
        {
            Assert.DoesNotContain(canary.Value, run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, run.StandardError, StringComparison.Ordinal);
            Assert.All(run.Logs, entry => Assert.DoesNotContain(canary.Value, string.Join('\n', entry.AllText()), StringComparison.Ordinal));
            Assert.DoesNotContain(ProfileMarker, run.StandardOutput, StringComparison.Ordinal);
        }

        foreach (var file in new[] { passOut, baseOut })
        {
            Assert.DoesNotContain(canary.Value, await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        }

        Assert.False(File.Exists(failOut));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AUtf8ProfileWithABomCanBeUsedInGateMode()
    {
        var profile = ProfileFile("\uFEFF" + ProfileText());
        var dataset = NewDataset(Case("offer-up", up: true));
        var embeddings = Embeddings(near: ["offer-up"], far: []);
        var screening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));

        var run = await RunAsync(Args(dataset, OutFile(), profile), screening, ranking, embeddings, Config(topN: 1));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("status=passed", run.Lines[^1]);
        Assert.NotEmpty(embeddings.InputsFor(ProfileMarker));
    }

    // ---- AC10: dispatch ------------------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvalRankingReachesTheRankingRunnerAndEvalExtractionStillReachesTheExtractionRunner()
    {
        var dataset = NewDataset(Case("ok-up-1", up: true));
        var outFile = OutFile();
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));

        var rankingRun = await RunAsync(
            Args(dataset, outFile), new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe"))), ranking, Embeddings(near: ["ok-up-1"], far: []), Config(topN: 1));
        // The ranking flags mean nothing to the extraction runner: it refuses them as before.
        var extractionRun = await RunAsync(
            ["eval", "extraction", "--dataset", dataset, "--out", OutFile(), "--profile", ProfileFile()],
            new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe"))), ranking, Embeddings(near: [], far: []), Config(topN: 1));

        Assert.Equal(0, rankingRun.ExitCode);
        Assert.Contains("mode=gate", rankingRun.Lines);
        Assert.True(File.Exists(outFile));
        Assert.Equal(2, extractionRun.ExitCode);
        Assert.Equal(["refused=bad_arguments"], extractionRun.Lines);
    }

    // ---- arrangement ---------------------------------------------------------------------------------------------------

    private sealed record EvalRun(int ExitCode, string StandardOutput, string StandardError, IReadOnlyCollection<CapturedLogEntry> Logs)
    {
        public IReadOnlyList<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }

    private sealed record OverrideRun(RecordingChatClient Screening, ScriptedChatClient Ranking, ScriptedEmbeddingGenerator Embeddings, JsonElement Metrics);

    /// <summary>
    /// The screening fake rejects screen-b with the embedded prompt and the pinned model, and screen-a (the 👍 one)
    /// when the system prompt or the model is overridden.
    /// </summary>
    private async Task<OverrideRun> ScreeningOverrideRunAsync(string[] extra)
    {
        var dataset = NewDataset(Case("screen-a", up: true), Case("screen-b", up: false), Case("ok-up-1", up: true), Case("pf-down", up: false));
        var embeddings = Embeddings(near: ["screen-a", "screen-b", "ok-up-1"], far: ["pf-down"]);
        var pinnedModel = EvalConfig.Load().Models.Screening;
        var screening = new RecordingChatClient((messages, options) =>
        {
            var overridden = SystemText(messages) != OfferScreen.SystemPrompt || options?.ModelId != pinnedModel;
            var rejected = overridden ? "screen-a" : "screen-b";
            return ScriptedAnswer.Reply(Fit(UserText(messages).Contains(rejected, StringComparison.Ordinal) ? "reject" : "maybe"));
        });
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));
        var outFile = OutFile();

        var run = await RunAsync([.. Args(dataset, outFile), .. extra], screening, ranking, embeddings, Config(topN: 3));

        Assert.NotEqual(3, run.ExitCode);
        using var metrics = Metrics(outFile);
        return new OverrideRun(screening, ranking, embeddings, metrics.RootElement.Clone());
    }

    private async Task<OverrideRun> OverrideRunAsync(string[] extra)
    {
        var dataset = NewDataset(Case("ok-up-1", up: true), Case("ok-up-2", up: true), Case("pf-down", up: false));
        var embeddings = Embeddings(near: ["ok-up-1", "ok-up-2"], far: ["pf-down"]);
        var screening = new RecordingChatClient((_, _) => ScriptedAnswer.Reply(Fit("maybe")));
        var ranking = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(Score(90)));
        var outFile = OutFile();

        var run = await RunAsync([.. Args(dataset, outFile), .. extra], screening, ranking, embeddings, Config(topN: 2));

        Assert.Equal(0, run.ExitCode);
        Assert.NotEmpty(embeddings.Calls);
        Assert.NotEmpty(screening.Calls);
        Assert.NotEmpty(ranking.Calls);
        using var metrics = Metrics(outFile);
        return new OverrideRun(screening, ranking, embeddings, metrics.RootElement.Clone());
    }

    private static void AssertRankingAndEmbeddingPinned(OverrideRun run)
    {
        var pinned = EvalConfig.Load();
        Assert.All(run.Ranking.Calls, c =>
        {
            Assert.Equal(pinned.Models.Ranking, c.Options?.ModelId);
            Assert.Equal(RankingJob.SystemPrompt, SystemText(c.Messages));
        });
        Assert.NotEmpty(run.Embeddings.Calls);
        Assert.All(run.Embeddings.Calls, c => Assert.Equal(pinned.Models.Embeddings, Assert.IsType<EmbeddingGenerationOptions>(c.Options).ModelId));
    }

    private static async Task<EvalRun> RunAsync(
        string[] args, IChatClient screening, IChatClient ranking, ScriptedEmbeddingGenerator embeddings, string configPath, Action<HostApplicationBuilder>? hook = null)
    {
        using var console = new CapturedConsole();
        var logs = new CollectingLoggerProvider();
        var exitCode = await WorkerHost.RunAsync(args, builder =>
        {
            builder.Services.AddSingleton<ILoggerProvider>(logs);
            builder.Services.AddKeyedSingleton(LlmSteps.Screening, screening);
            builder.Services.AddKeyedSingleton(LlmSteps.Ranking, ranking);
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
            hook?.Invoke(builder);
        }, configPath);
        return new EvalRun(exitCode, console.StandardOutput, console.StandardError, logs.Entries);
    }

    private string[] Args(string dataset, string outFile, string? profile = null) =>
        ["eval", "ranking", "--dataset", dataset, "--profile", profile ?? ProfileFile(), "--out", outFile];

    private static ScriptedEmbeddingGenerator Embeddings(string[] near, string[] far)
    {
        var generator = new ScriptedEmbeddingGenerator().On(ProfileMarker, Near);
        foreach (var marker in near)
        {
            generator.On(marker, Near);
        }

        foreach (var marker in far)
        {
            generator.On(marker, Far);
        }

        return generator;
    }

    private static string ProfileText(string? extra = null) => $"""
        ## CV summary
        {ProfileMarker} Oakhallow (fictional) builds tide-chart search tools for an invented harbour. {extra}

        ## Must-haves
        - Hands-on retrieval work

        ## Deal-breakers
        - skill: COBOL

        ## Preferences
        - Small teams near the made-up Brindle Bay
        """;

    private string ProfileFile(string? text = null)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(path, text ?? ProfileText());
        return path;
    }

    private string Config(int topN, bool cascade = true, decimal? threshold = null)
    {
        var tracked = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Evals", "eval-config.json")))!.AsObject();
        tracked["pipeline"]!["prefilter"] = new JsonObject { ["topN"] = topN };
        tracked["pipeline"]!["cascade"] = new JsonObject { ["enabled"] = cascade };
        if (threshold is { } value)
        {
            tracked["thresholds"] = new JsonObject { ["rankingPrecisionAt5"] = value };
        }

        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + "-eval-config.json");
        File.WriteAllText(path, tracked.ToJsonString());
        return path;
    }

    private string NewDataset(params JsonObject[] cases) => RawDataset(cases.Select(c => c.ToJsonString()).ToArray());

    private string RawDataset(params string[] lines)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllLines(Path.Combine(directory, "cases.jsonl"), lines);
        return directory;
    }

    private string OutFile() => Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");

    private static JsonDocument Metrics(string path) => JsonDocument.Parse(File.ReadAllText(path));

    private static JsonObject Case(string id, bool up, string[]? skills = null, string? extra = null) => new()
    {
        ["id"] = id,
        ["label"] = up ? "up" : "down",
        ["payload"] = $"Synthetic offer {id}. A made-up role for tests. {extra}",
        ["offer"] = new JsonObject
        {
            ["title"] = $"Synthetic Engineer {id}",
            ["url"] = $"https://example.test/offers/{id}",
            ["company"] = extra is null ? "Synthetic Company" : "Synthetic Company " + extra,
            ["seniority"] = "senior",
            ["contractTypes"] = new JsonArray("B2B"),
            ["salaryRanges"] = new JsonArray(new JsonObject
            {
                ["contractType"] = "B2B",
                ["min"] = 200,
                ["max"] = 250,
                ["currency"] = "PLN",
                ["period"] = "hour",
            }),
            ["workMode"] = "remote",
            ["locations"] = new JsonArray("Invented City"),
            ["requiredSkills"] = new JsonArray((skills ?? ["C#"]).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["niceToHaveSkills"] = new JsonArray(),
            ["postedDate"] = "2026-12-01",
        },
    };

    private static string Fit(string fit) => new JsonObject { ["fit"] = fit }.ToJsonString();

    private static string Score(int score) => new JsonObject { ["score"] = score, ["reason"] = "Synthetic reason.", ["gaps"] = new JsonArray() }.ToJsonString();

    private static string UserText(IEnumerable<ChatMessage> messages) =>
        string.Join('\n', messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

    private static string SystemText(IEnumerable<ChatMessage> messages) => Assert.Single(messages, m => m.Role == ChatRole.System).Text;

    /// <summary>A chat client whose answer may depend on the whole request (system prompt, options); records every call.</summary>
    private sealed class RecordingChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ScriptedAnswer> respond) : IChatClient
    {
        private readonly ConcurrentQueue<FakeChatCall> _calls = new();

        public FakeChatCall[] Calls => _calls.ToArray();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var received = messages.ToList();
            _calls.Enqueue(new FakeChatCall(received, options, options.CarriesProfileData()));
            var answer = respond(received, options);
            if (answer.Exception is { } exception)
            {
                throw exception;
            }

            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, answer.Text));
            if (answer.Cost is { } cost)
            {
                response.AdditionalProperties = new AdditionalPropertiesDictionary { [LlmUsage.CostKey] = cost };
            }

            return Task.FromResult(response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The recording chat client does not stream.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
