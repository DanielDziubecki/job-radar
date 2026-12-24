using System.Diagnostics;
using System.Net;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Llm;

/// <summary>The OpenRouter chat and embedding clients in the worker host, against a recording fake handler. No network, no database.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class OpenRouterClientTests
{
    private const string ExtractModel = "test/extract";
    private const string RankModel = "test/rank";
    private const string ScreenModel = "test/screen";
    private const string TailorModel = "test/tailor";
    private const string EmbedModel = "test/embed";
    private const string IgnoredKeyTemplate = "The configured Llm:ApiKey is ignored: the key is read only from the environment variable Llm__ApiKey";
    private const string NotConfiguredTemplate = "LLM embedding model is not configured";
    private const string PinnedTemplate = "LLM embedding model is pinned to {EmbeddingModel}";

    public static TheoryData<string> Steps => new() { LlmSteps.Extraction, LlmSteps.Ranking };

    // ---- AC1, AC2, AC14: endpoints, key, models, usage.include ----------------------------------------

    [Fact]
    public async Task EachStepSendsItsConfiguredModelWithTheKeyAndUsageIncludeToChatCompletions()
    {
        var key = SyntheticLlmKey.Create("steps");
        await using var host = await LlmHost.StartAsync(key: key);

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");
        await host.Chat(LlmSteps.Ranking).GetResponseAsync("hello");

        Assert.Equal(2, host.Requests.Count);
        var (first, second) = (host.Requests[0], host.Requests[1]);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal(HttpMethod.Post, r.Method);
            Assert.Equal("https://openrouter.ai/api/v1/chat/completions", r.Uri?.AbsoluteUri);
            Assert.Equal($"Bearer {key}", r.Authorization);
            Assert.True(Body(r).GetProperty("usage").GetProperty("include").GetBoolean());
        });
        Assert.Equal(ExtractModel, Body(first).GetProperty("model").GetString());
        Assert.Equal(RankModel, Body(second).GetProperty("model").GetString());
    }

    [Fact]
    public async Task TheEmbeddingGeneratorSendsThePinnedModelAndReturnsTheHandlersVector()
    {
        var key = SyntheticLlmKey.Create("embed");
        await using var host = await LlmHost.StartAsync(key: key);

        var embedding = await host.Embeddings.GenerateAsync("some text");

        var request = Assert.Single(host.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"Bearer {key}", request.Authorization);
        Assert.Equal("https://openrouter.ai/api/v1/embeddings", request.Uri?.AbsoluteUri);
        Assert.Equal(EmbedModel, Body(request).GetProperty("model").GetString());
        Assert.Equal([0.25f, -0.5f, 0.75f], embedding.Vector.ToArray());
    }

    [Fact]
    public async Task AConfiguredBaseUrlIsUsedForChatAndEmbeddings()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:BaseUrl"] = "https://llm.example.test/v1" });

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");
        await host.Embeddings.GenerateAsync("text");

        Assert.Equal(
            ["https://llm.example.test/v1/chat/completions", "https://llm.example.test/v1/embeddings"],
            host.Requests.Select(r => r.Uri?.AbsoluteUri));
    }

    // ---- AC3, AC4: profile-data marker ----------------------------------------------------------------

    [Fact]
    public async Task AMarkedChatRequestCarriesZdrAndDenyAndNotTheMarker()
    {
        await using var host = await LlmHost.StartAsync();

        await host.Chat(LlmSteps.Ranking).GetResponseAsync("hello", new ChatOptions().WithProfileData());

        var request = Assert.Single(host.Requests);
        AssertPrivacyPolicy(request);
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("profile_data", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMarkedEmbeddingRequestCarriesZdrAndDenyAndNotTheMarker()
    {
        var key = SyntheticLlmKey.Create("marked-embed");
        await using var host = await LlmHost.StartAsync(key: key);

        await host.Embeddings.GenerateAsync("text", new EmbeddingGenerationOptions().WithProfileData());

        var request = Assert.Single(host.Requests);
        Assert.Equal($"Bearer {key}", request.Authorization);
        AssertPrivacyPolicy(request);
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("profile_data", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnmarkedChatAndEmbeddingRequestsHaveNoProviderPolicy()
    {
        await using var host = await LlmHost.StartAsync(new()
        {
            ["Llm:Limits:Ranking:MaxOutputTokens"] = "321",
            ["Llm:Limits:Screening:MaxOutputTokens"] = "123",
        });

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello", new ChatOptions());
        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");
        await host.Chat(LlmSteps.Ranking).GetResponseAsync("hello");
        await host.Chat(LlmSteps.Screening).GetResponseAsync("hello");
        await host.Embeddings.GenerateAsync("text", new EmbeddingGenerationOptions());
        await host.Embeddings.GenerateAsync("text");

        var bodies = host.Requests.Select(Body).ToArray();
        Assert.All(bodies, body => Assert.False(body.TryGetProperty("provider", out _)));
        Assert.Equal([ExtractModel, ExtractModel, RankModel, ScreenModel, EmbedModel, EmbedModel],
            bodies.Select(body => body.GetProperty("model").GetString()));
        Assert.Equal([4096, 4096, 321, 123], bodies.Take(4).Select(body => body.GetProperty("max_tokens").GetInt32()));
    }

    // ---- AC23: per-call overrides are rejected --------------------------------------------------------

    public static TheoryData<string, bool, string> ChatOverrides()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var step in new[] { LlmSteps.Extraction, LlmSteps.Ranking })
        {
            foreach (var marked in new[] { false, true })
            {
                foreach (var kind in new[] { "ModelId", "provider-zdr", "provider-allow", "RawRepresentationFactory", "reasoning", "Reasoning" })
                {
                    data.Add(step, marked, kind);
                }
            }
        }

        foreach (var kind in new[] { "ModelId", "provider-zdr", "provider-allow", "RawRepresentationFactory" })
        {
            data.Add(LlmSteps.Tailoring, true, kind);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ChatOverrides))]
    public async Task AChatOptionThatChangesTheModelOrPolicyIsRejectedBeforeSending(string step, bool marked, string kind)
    {
        await using var host = await LlmHost.StartAsync();
        var options = new ChatOptions();
        if (marked)
        {
            options.WithProfileData();
        }

        switch (kind)
        {
            case "ModelId":
                options.ModelId = "other/model";
                break;
            case "provider-zdr":
                options.AdditionalProperties ??= [];
                options.AdditionalProperties["provider"] = new Dictionary<string, object> { ["zdr"] = false };
                break;
            case "provider-allow":
                options.AdditionalProperties ??= [];
                options.AdditionalProperties["provider"] = new Dictionary<string, object> { ["data_collection"] = "allow" };
                break;
            case "reasoning" or "Reasoning":
                options.AdditionalProperties ??= [];
                options.AdditionalProperties[kind] = new Dictionary<string, object> { ["effort"] = "high" };
                break;
            default:
                options.RawRepresentationFactory = _ => new OpenAI.Chat.ChatCompletionOptions();
                break;
        }

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => host.Chat(step).GetResponseAsync("hello", options));

        var named = kind.StartsWith("provider", StringComparison.Ordinal) ? "provider" : kind == "Reasoning" ? "reasoning" : kind;
        Assert.Contains(named, error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    public static TheoryData<bool, string> EmbeddingOverrides()
    {
        var data = new TheoryData<bool, string>();
        foreach (var marked in new[] { false, true })
        {
            foreach (var kind in new[] { "ModelId", "provider-zdr", "provider-allow", "RawRepresentationFactory" })
            {
                data.Add(marked, kind);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EmbeddingOverrides))]
    public async Task AnEmbeddingOptionThatChangesTheModelOrPolicyIsRejectedBeforeSending(bool marked, string kind)
    {
        await using var host = await LlmHost.StartAsync();
        var options = new EmbeddingGenerationOptions();
        if (marked)
        {
            options.WithProfileData();
        }

        switch (kind)
        {
            case "ModelId":
                options.ModelId = "other/model";
                break;
            case "provider-zdr":
                options.AdditionalProperties ??= [];
                options.AdditionalProperties["provider"] = new Dictionary<string, object> { ["zdr"] = false };
                break;
            case "provider-allow":
                options.AdditionalProperties ??= [];
                options.AdditionalProperties["provider"] = new Dictionary<string, object> { ["data_collection"] = "allow" };
                break;
            default:
                options.RawRepresentationFactory = _ => new OpenAI.Embeddings.EmbeddingGenerationOptions();
                break;
        }

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => host.Embeddings.GenerateAsync(["text"], options));

        Assert.Contains(kind.StartsWith("provider", StringComparison.Ordinal) ? "provider" : kind, error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    public static TheoryData<string, bool> StepsAndMarks() => new()
    {
        { LlmSteps.Extraction, false },
        { LlmSteps.Extraction, true },
        { LlmSteps.Ranking, false },
        { LlmSteps.Ranking, true },
    };

    [Theory]
    [MemberData(nameof(StepsAndMarks))]
    public async Task AChatModelIdEqualToTheStepsConfiguredModelIsAccepted(string step, bool marked)
    {
        var configured = step == LlmSteps.Extraction ? ExtractModel : RankModel;
        await using var host = await LlmHost.StartAsync();
        var options = new ChatOptions { ModelId = configured };
        if (marked)
        {
            options.WithProfileData();
        }

        await host.Chat(step).GetResponseAsync("hello", options);

        var request = Assert.Single(host.Requests);
        Assert.Equal(configured, Body(request).GetProperty("model").GetString());
        if (marked)
        {
            AssertPrivacyPolicy(request);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmbeddingModelIdEqualToTheConfiguredModelIsAccepted(bool marked)
    {
        await using var host = await LlmHost.StartAsync();
        var options = new EmbeddingGenerationOptions { ModelId = EmbedModel };
        if (marked)
        {
            options.WithProfileData();
        }

        await host.Embeddings.GenerateAsync(["text"], options);

        var request = Assert.Single(host.Requests);
        Assert.Equal(EmbedModel, Body(request).GetProperty("model").GetString());
        if (marked)
        {
            AssertPrivacyPolicy(request);
        }
    }

    // ---- AC16, AC17, AC18: no redirects, no streaming ------------------------------------------------

    [Fact]
    public async Task TheProductionOpenRouterPrimaryHandlerNeverFollowsRedirects()
    {
        await using var host = await LlmHost.StartAsync(fakeHandler: false);

        using var handler = host.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("OpenRouter");
        HttpMessageHandler current = handler;
        while (current is DelegatingHandler delegating && delegating.InnerHandler is not null)
        {
            current = delegating.InnerHandler;
        }

        var primary = Assert.IsType<SocketsHttpHandler>(current);
        Assert.False(primary.AllowAutoRedirect);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task ARedirectAnswerFailsTheCallWithoutFollowingIt(HttpStatusCode status)
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Location = new Uri("https://elsewhere.example.test/v1/chat/completions");
            return response;
        };

        await Assert.ThrowsAnyAsync<Exception>(() => host.Chat(LlmSteps.Extraction).GetResponseAsync("hello", new ChatOptions().WithProfileData()));

        var request = Assert.Single(host.Requests);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", request.Uri?.AbsoluteUri);
    }

    [Theory]
    [MemberData(nameof(Steps))]
    [InlineData(LlmSteps.Tailoring)]
    public async Task StreamingIsRejectedWithoutARequest(string step)
    {
        await using var host = await LlmHost.StartAsync();
        var options = step == LlmSteps.Tailoring ? new ChatOptions().WithProfileData() : null;

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var update in host.Chat(step).GetStreamingResponseAsync("hello", options))
            {
                Assert.Fail($"unexpected update {update}");
            }
        });

        Assert.Empty(host.Requests);
    }

    // ---- AC5, AC6: usage and cost on the span --------------------------------------------------------

    [Fact]
    public async Task AChatCallRecordsUsageAndCostOnOneJobRadarSpan()
    {
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal("chat", span.Tag("gen_ai.operation.name"));
        Assert.Equal(ExtractModel, span.Tag("gen_ai.request.model"));
        Assert.Equal(120L, span.Activity.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(30L, span.Activity.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal(0.00042, span.Activity.GetTagItem("gen_ai.usage.cost"));
        Assert.Equal(ActivityStatusCode.Unset, span.Activity.Status);
    }

    [Fact]
    public async Task AChatCallReturnsTheReportedCostOnTheResponseAndKeepsItOnTheSpan()
    {
        await using var host = await LlmHost.StartAsync();

        var response = await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        Assert.NotNull(response.AdditionalProperties);
        Assert.Equal(0.00042, response.AdditionalProperties[LlmUsage.CostKey]);
        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal(0.00042, span.Activity.GetTagItem("gen_ai.usage.cost"));
    }

    [Fact]
    public async Task AChatAnswerWithoutUsageHasNoCostOnTheResponse()
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson("plain answer", null));

        var response = await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        Assert.False(response.AdditionalProperties?.ContainsKey(LlmUsage.CostKey) ?? false);
    }

    [Fact]
    public async Task AnEmbeddingCallRecordsUsageAndCostOnOneJobRadarSpan()
    {
        await using var host = await LlmHost.StartAsync();

        await host.Embeddings.GenerateAsync("text");

        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal("embeddings", span.Tag("gen_ai.operation.name"));
        Assert.Equal(EmbedModel, span.Tag("gen_ai.request.model"));
        Assert.Equal(12L, span.Activity.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(0.00001, span.Activity.GetTagItem("gen_ai.usage.cost"));
    }

    [Fact]
    public async Task AnEmbeddingCallReturnsTheReportedCostOnTheResultAndKeepsItOnTheSpan()
    {
        await using var host = await LlmHost.StartAsync();

        var result = await host.Embeddings.GenerateAsync(["text"]);

        Assert.NotNull(result.AdditionalProperties);
        Assert.Equal(0.00001, result.AdditionalProperties[LlmUsage.CostKey]);
        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal(0.00001, span.Activity.GetTagItem("gen_ai.usage.cost"));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":12,"total_tokens":12}""")]
    [InlineData(null)]
    public async Task AnEmbeddingAnswerWithoutReportedCostHasNoCostOnTheResult(string? usage)
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.EmbeddingJson([1f, 2f], usage));

        var result = await host.Embeddings.GenerateAsync(["text"]);

        Assert.False(result.AdditionalProperties?.ContainsKey(LlmUsage.CostKey) ?? false);
    }

    [Theory]
    [InlineData("""{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150}""")]
    [InlineData(null)]
    public async Task AChatAnswerWithoutCostOrUsageStillReturnsTheTextAndHasNoCostTag(string? usage)
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson("plain answer", usage));

        var response = await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        Assert.Equal("plain answer", response.Text);
        var span = Assert.Single(host.JobRadarSpans());
        Assert.Null(span.Activity.GetTagItem("gen_ai.usage.cost"));
    }

    // ---- #421: finish reason and reasoning tokens ------------------------------------------------------

    private const string TruncatedUsage =
        """{"prompt_tokens":120,"completion_tokens":2048,"total_tokens":2168,"cost":0.0021,"completion_tokens_details":{"reasoning_tokens":2048}}""";

    [Fact]
    public async Task AChatAnswerCutOffByLengthTagsItsSpanWithTheFinishReasonAndTheReasoningTokens()
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(string.Empty, TruncatedUsage, "length"));

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal(["length"], Assert.IsType<string[]>(span.Activity.GetTagItem("gen_ai.response.finish_reasons")));
        Assert.Equal(2048L, span.Activity.GetTagItem("gen_ai.usage.reasoning_tokens"));
        Assert.Equal(120L, span.Activity.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(2048L, span.Activity.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal(0.0021, span.Activity.GetTagItem("gen_ai.usage.cost"));
    }

    [Fact]
    public async Task AChatAnswerCutOffByLengthReturnsTheFinishReasonAndTheReasoningTokensOnTheResponse()
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(string.Empty, TruncatedUsage, "length"));

        var response = await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.NotNull(response.AdditionalProperties);
        Assert.Equal(2048L, response.AdditionalProperties[LlmUsage.ReasoningTokensKey]);
        Assert.Equal(0.0021, response.AdditionalProperties[LlmUsage.CostKey]);
    }

    [Theory]
    [InlineData("""{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150,"cost":0.00042}""")]
    [InlineData(null)]
    public async Task AChatAnswerThatStoppedWithoutReasoningDetailsTagsStopAndHasNoReasoningTokens(string? usage)
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson("plain answer", usage, "stop"));

        var response = await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        Assert.Equal("plain answer", response.Text);
        Assert.False(response.AdditionalProperties?.ContainsKey(LlmUsage.ReasoningTokensKey) ?? false);
        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal(["stop"], Assert.IsType<string[]>(span.Activity.GetTagItem("gen_ai.response.finish_reasons")));
        Assert.Null(span.Activity.GetTagItem("gen_ai.usage.reasoning_tokens"));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":12,"total_tokens":12}""")]
    [InlineData(null)]
    public async Task AnEmbeddingAnswerWithoutCostOrUsageStillReturnsTheVectorAndHasNoCostTag(string? usage)
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.EmbeddingJson([1f, 2f], usage));

        var embedding = await host.Embeddings.GenerateAsync("text");

        Assert.Equal([1f, 2f], embedding.Vector.ToArray());
        var span = Assert.Single(host.JobRadarSpans());
        Assert.Null(span.Activity.GetTagItem("gen_ai.usage.cost"));
    }

    // ---- AC7, AC19, AC20: no content in spans, logs or errors ----------------------------------------

    [Fact]
    public async Task NoPromptCompletionOrEmbeddingInputReachesSpansOrLogs()
    {
        var prompt = Sentinel("prompt");
        var completion = Sentinel("completion");
        var input = Sentinel("input");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();
        host.Handler.Respond = r => r.Uri?.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal) == true
            ? RecordingHttpHandler.DefaultResponse(r)
            : RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(completion, """{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2,"cost":0.1}"""));

        var answer = await host.Chat(LlmSteps.Extraction).GetResponseAsync($"tell me about {prompt}");
        var embedding = await host.Embeddings.GenerateAsync($"embed {input}", new EmbeddingGenerationOptions().WithProfileData());

        Assert.Equal(completion, answer.Text);
        Assert.Equal([0.25f, -0.5f, 0.75f], embedding.Vector.ToArray());
        var embeddingSpan = Assert.Single(host.JobRadarSpans(), s => s.Tag("gen_ai.operation.name") == "embeddings");
        Assert.Equal(EmbedModel, embeddingSpan.Tag("gen_ai.request.model"));
        Assert.Equal(12L, embeddingSpan.Activity.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(0.00001, embeddingSpan.Activity.GetTagItem("gen_ai.usage.cost"));
        host.AssertNowhere(prompt, completion, input);
    }

    [Fact]
    public async Task AChatHttpErrorNamesTheStatusAndLeaksNoBody()
    {
        var prompt = Sentinel("prompt");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"bad prompt " + prompt + "\"}}");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.Chat(LlmSteps.Extraction).GetResponseAsync($"tell me about {prompt}"));

        AssertFailedWithoutSentinel(host, error, "chat", prompt);
    }

    [Fact]
    public async Task AnEmbeddingHttpErrorNamesTheStatusAndLeaksNoBody()
    {
        var input = Sentinel("input");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"bad input " + input + "\"}}");

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            host.Embeddings.GenerateAsync([$"embed {input}"], new EmbeddingGenerationOptions().WithProfileData()));

        AssertFailedWithoutSentinel(host, error, "embeddings", input);
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("embeddings")]
    public async Task ATransportTimeoutFailsTheCallAndMarksTheSpanFailedWithOnlyTheExceptionType(string operation)
    {
        await using var host = await LlmHost.StartAsync();
        // How HttpClient reports its own timeout: a TaskCanceledException the caller's token did not cause.
        host.Handler.Respond = _ => throw new TaskCanceledException("The request timed out.", new TimeoutException());

        var error = await Assert.ThrowsAsync<LlmRequestFailedException>(() => Call(host, operation, CancellationToken.None));

        Assert.Null(error.InnerException);
        var span = Assert.Single(host.JobRadarSpans(), s => s.Tag("gen_ai.operation.name") == operation);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal(error.GetType().Name, span.Activity.StatusDescription);
    }

    public static TheoryData<string, string> TransportFailures()
    {
        var data = new TheoryData<string, string>();
        foreach (var operation in new[] { "chat", "embeddings" })
        {
            foreach (var failure in new[] { "request-exception", "unreadable-body", "malformed-json" })
            {
                data.Add(operation, failure);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TransportFailures))]
    public async Task ATransportOrDecodingFailureReachesTheCallerWithoutRemoteText(string operation, string failure)
    {
        var remote = Sentinel("remote");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();
        host.Handler.Respond = failure switch
        {
            // What HttpClient throws for an invalid status line: the remote text in the message and inner chain.
            "request-exception" => _ => throw new HttpRequestException(
                $"Received an invalid status line: '{remote}'.", new IOException($"remote said {remote}")),
            "unreadable-body" => _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingStream($"remote said {remote}")),
            },
            _ => _ => RecordingHttpHandler.Json(HttpStatusCode.OK, "{\"choices\":" + remote + "}"),
        };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Call(host, operation, CancellationToken.None));

        Assert.IsType<LlmRequestFailedException>(error);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(remote, error.ToString(), StringComparison.Ordinal);
        var span = Assert.Single(host.JobRadarSpans(), s => s.Tag("gen_ai.operation.name") == operation);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.Equal(nameof(LlmRequestFailedException), span.Activity.StatusDescription);
        host.AssertNowhere(remote);
    }

    /// <summary>A response body that fails while it is read, with remote text in the exception.</summary>
    private sealed class FailingStream(string message) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException(message);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException(message));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(new IOException(message));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("embeddings")]
    public async Task ACallerCancellationIsNotRecordedAsAFailedSpan(string operation)
    {
        await using var host = await LlmHost.StartAsync();
        using var cancellation = new CancellationTokenSource();
        host.Handler.Respond = request =>
        {
            if (request.Uri?.AbsolutePath.EndsWith("/models", StringComparison.Ordinal) == true)
            {
                return RecordingHttpHandler.Json(HttpStatusCode.OK, """{"data":[]}""");
            }

            cancellation.Cancel();
            throw new TaskCanceledException("The operation was canceled.", null, cancellation.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(host, operation, cancellation.Token));

        var span = Assert.Single(host.JobRadarSpans(), s => s.Tag("gen_ai.operation.name") == operation);
        Assert.NotEqual(ActivityStatusCode.Error, span.Activity.Status);
    }

    private static Task Call(LlmHost host, string operation, CancellationToken cancellationToken) =>
        operation == "chat"
            ? host.Chat(LlmSteps.Extraction).GetResponseAsync("hello", cancellationToken: cancellationToken)
            : host.Embeddings.GenerateAsync(["text"], cancellationToken: cancellationToken);

    // ---- AC8, AC9, AC10, AC12, AC13, AC15: configuration and the key ----------------------------------

    [Fact]
    public async Task WithoutKeyAndSettingsTheHostRunsAndLogsOnlyThatTheEmbeddingModelIsNotConfigured()
    {
        await using var host = await LlmHost.StartAsync(LlmHost.Blank(), key: null);
        await host.StopAsync();

        Assert.DoesNotContain(host.Logs.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Information && e.Template == NotConfiguredTemplate);
    }

    [Fact]
    public async Task WithoutKeyEveryCallThrowsNamingTheKeySettingAndSendsNothing()
    {
        await using var host = await LlmHost.StartAsync(key: null);

        foreach (var step in new[] { LlmSteps.Extraction, LlmSteps.Ranking })
        {
            var chatError = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Chat(step).GetResponseAsync("hello"));
            Assert.Contains("Llm:ApiKey", chatError.Message, StringComparison.Ordinal);
        }

        var embeddingError = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Embeddings.GenerateAsync("text"));
        Assert.Contains("Llm:ApiKey", embeddingError.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeyInConfigurationIsIgnoredWithAWarningAndNeverSent(bool viaCommandLine)
    {
        using var environment = AmbientLlmEnvironment.WithoutKey();
        var configured = SyntheticLlmKey.Create("configured");
        await using var host = viaCommandLine
            ? await LlmHost.StartAsync(key: LlmHost.DefaultProvider, args: [$"--Llm:ApiKey={configured}"])
            : await LlmHost.StartAsync(new() { ["Llm:ApiKey"] = configured }, key: LlmHost.DefaultProvider);

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Chat(LlmSteps.Extraction).GetResponseAsync("hello"));

        Assert.Contains("Llm:ApiKey", error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Template == IgnoredKeyTemplate);
        Assert.Contains("Llm__ApiKey", warning.Message, StringComparison.Ordinal);
        host.AssertNoLogContains(configured);
    }

    // ---- #129 AC7: one keyed client per market step, each with its own model ---------------------------

    public static TheoryData<string, string> MarketSteps => new()
    {
        { LlmSteps.MarketClassify, "MarketClassify" },
        { LlmSteps.MarketFilters, "MarketFilters" },
        { LlmSteps.MarketRerank, "MarketRerank" },
        { LlmSteps.MarketAnswer, "MarketAnswer" },
    };

    [Fact]
    public async Task EachMarketStepSendsItsOwnConfiguredModel()
    {
        await using var host = await LlmHost.StartAsync(new()
        {
            ["Llm:Steps:MarketClassify:Model"] = "test/market-classify",
            ["Llm:Steps:MarketFilters:Model"] = "test/market-filters",
            ["Llm:Steps:MarketRerank:Model"] = "test/market-rerank",
            ["Llm:Steps:MarketAnswer:Model"] = "test/market-answer",
        });

        await host.Chat(LlmSteps.MarketClassify).GetResponseAsync("hello");
        await host.Chat(LlmSteps.MarketFilters).GetResponseAsync("hello");
        await host.Chat(LlmSteps.MarketRerank).GetResponseAsync("hello");
        await host.Chat(LlmSteps.MarketAnswer).GetResponseAsync("hello");

        Assert.Equal(
            ["test/market-classify", "test/market-filters", "test/market-rerank", "test/market-answer"],
            host.Requests.Select(r => Body(r).GetProperty("model").GetString()));
    }

    [Theory]
    [MemberData(nameof(MarketSteps))]
    public async Task ABlankMarketStepModelThrowsNamingItsSettingAndSendsNothing(string step, string section)
    {
        await using var host = await LlmHost.StartAsync(new() { [$"Llm:Steps:{section}:Model"] = string.Empty });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Chat(step).GetResponseAsync("hello"));

        Assert.Equal($"Llm:Steps:{section}:Model", error.Setting);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("Ranking")]
    [InlineData("Embeddings")]
    public async Task ABlankModelThrowsNamingItsSettingAndSendsNothing(string blank)
    {
        var setting = blank == "Ranking" ? "Llm:Steps:Ranking:Model" : "Llm:Embeddings:Model";
        await using var host = await LlmHost.StartAsync(new() { [setting] = string.Empty });

        var error = blank == "Ranking"
            ? await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Chat(LlmSteps.Ranking).GetResponseAsync("hello"))
            : await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Embeddings.GenerateAsync("text"));

        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task APinnedEmbeddingModelIsLoggedAtStartupWithoutTheKey()
    {
        var key = SyntheticLlmKey.Create("pinned");
        await using var host = await LlmHost.StartAsync(key: key);

        var entry = Assert.Single(host.Logs.Entries, e => e.Template == PinnedTemplate);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(entry.State, p => p.Key == "EmbeddingModel" && Equals(p.Value, EmbedModel));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Template == NotConfiguredTemplate);
        host.AssertNoLogContains(key);
    }

    [Fact]
    public async Task ABlankEmbeddingModelIsLoggedAsNotConfiguredWithoutTheKey()
    {
        var key = SyntheticLlmKey.Create("unpinned");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Embeddings:Model"] = string.Empty }, key: key);

        var entry = Assert.Single(host.Logs.Entries, e => e.Template == NotConfiguredTemplate);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.DoesNotContain(host.Logs.Entries, e => e.Template == PinnedTemplate);
        host.AssertNoLogContains(key);
    }

    [Theory]
    [InlineData("http://llm.example.test/v1", "HTTPS")]
    [InlineData("llm.example.test/v1", "malformed")]
    [InlineData("/v1", "malformed")]
    [InlineData("https://user:pw@llm.example.test/v1", "credentials")]
    [InlineData("https://llm.example.test/v1?x=1", "query")]
    [InlineData("https://llm.example.test/v1#x", "fragment")]
    public async Task AnInvalidBaseUrlWarnsAtStartupAndEveryCallThrowsWithoutARequest(string baseUrl, string reason)
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:BaseUrl"] = baseUrl });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Chat(LlmSteps.Extraction).GetResponseAsync("hello"));

        Assert.Contains("Llm:BaseUrl", error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("Llm:BaseUrl", warning.Message, StringComparison.Ordinal);
        Assert.Contains(reason, warning.Message, StringComparison.Ordinal);
        host.AssertNoLogContains(baseUrl);
    }

    // ---- AC11, AC24: the key from the environment ---------------------------------------------------

    [Fact]
    public async Task TheDefaultProviderSendsTheEnvironmentKeyAndNeverLogsIt()
    {
        var key = SyntheticLlmKey.Create("env");
        using var environment = AmbientLlmEnvironment.WithKey(key);
        await using (var host = await LlmHost.StartAsync(key: LlmHost.DefaultProvider))
        {
            host.AssertTraceProbesCaptured();

            await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");
            await host.StopAsync();

            var request = Assert.Single(host.Requests);
            Assert.Equal($"Bearer {key}", request.Authorization);
            Assert.DoesNotContain(host.Logs.Entries, e => e.Template == IgnoredKeyTemplate);
            host.AssertNoLogContains(key);
        }

        using (AmbientLlmEnvironment.WithoutKey())
        {
            Assert.Null(new EnvironmentLlmApiKeyProvider().GetApiKey());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEnvironmentKeyWinsOverAConfiguredKeyWhichIsReportedAsIgnored(bool viaCommandLine)
    {
        var environmentKey = SyntheticLlmKey.Create("env");
        var configuredKey = SyntheticLlmKey.Create("configured");
        using var environment = AmbientLlmEnvironment.WithKey(environmentKey);
        await using var host = viaCommandLine
            ? await LlmHost.StartAsync(key: LlmHost.DefaultProvider, args: [$"--Llm:ApiKey={configuredKey}"])
            : await LlmHost.StartAsync(new() { ["Llm:ApiKey"] = configuredKey }, key: LlmHost.DefaultProvider);
        host.AssertTraceProbesCaptured();

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");
        await host.StopAsync();

        var request = Assert.Single(host.Requests);
        Assert.Equal($"Bearer {environmentKey}", request.Authorization);
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Template == IgnoredKeyTemplate);
        Assert.Contains("Llm__ApiKey", warning.Message, StringComparison.Ordinal);
        host.AssertNoLogContains(environmentKey, configuredKey);
    }

    // ---- AC22: shipped settings ---------------------------------------------------------------------

    [Fact]
    public void TheShippedSettingsPointAtOpenRouterWithThePinnedEmbeddingModelBlankStepModelsAndNoKey()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        Assert.Equal("https://openrouter.ai/api/v1", configuration["Llm:BaseUrl"]);
        Assert.Equal(string.Empty, configuration["Llm:Steps:Extraction:Model"]);
        Assert.Equal(string.Empty, configuration["Llm:Steps:Ranking:Model"]);
        Assert.Equal(string.Empty, configuration["Llm:Steps:Tailoring:Model"]);
        Assert.Equal("openai/text-embedding-3-small", configuration["Llm:Embeddings:Model"]);
        Assert.DoesNotContain(
            configuration.GetSection("Llm").GetChildren(),
            c => string.Equals(c.Key, "ApiKey", StringComparison.OrdinalIgnoreCase));
    }

    // ---- #126 AC12: the shipped pin in the worker host, and the environment override ---------------------

    [Fact]
    public async Task TheWorkerHostOnTheShippedSettingsLogsThePinnedEmbeddingModelAtStartup()
    {
        var previous = Environment.GetEnvironmentVariable(EmbeddingModelVariable);
        Environment.SetEnvironmentVariable(EmbeddingModelVariable, null);
        try
        {
            var logs = new CollectingLoggerProvider();
            using var host = await StartShippedSettingsHostAsync(logs);
            await host.StopAsync();

            var entry = Assert.Single(logs.Entries, e => e.Template == PinnedTemplate);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Contains(entry.State, p => p.Key == "EmbeddingModel" && Equals(p.Value, "openai/text-embedding-3-small"));
            Assert.DoesNotContain(logs.Entries, e => e.Template == NotConfiguredTemplate);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EmbeddingModelVariable, previous);
        }
    }

    [Fact]
    public async Task AnLlmEmbeddingsModelEnvironmentVariableOverridesTheShippedPinAtStartup()
    {
        var overrideModel = $"test/override-{Guid.NewGuid():N}";
        var previous = Environment.GetEnvironmentVariable(EmbeddingModelVariable);
        Environment.SetEnvironmentVariable(EmbeddingModelVariable, overrideModel);
        try
        {
            var logs = new CollectingLoggerProvider();
            using var host = await StartShippedSettingsHostAsync(logs);
            await host.StopAsync();

            var entry = Assert.Single(logs.Entries, e => e.Template == PinnedTemplate);
            Assert.Contains(entry.State, p => p.Key == "EmbeddingModel" && Equals(p.Value, overrideModel));
            Assert.DoesNotContain(logs.Entries, e => e.Template == NotConfiguredTemplate);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EmbeddingModelVariable, previous);
        }
    }

    private const string EmbeddingModelVariable = "Llm__Embeddings__Model";

    /// <summary>
    /// The real worker host over the shipped appsettings.json with telemetry isolated but the shipped
    /// Llm:Embeddings:Model pin left in place, so the startup log shows what a deployment without an
    /// Llm__Embeddings__Model variable logs. No database and no ingestion.
    /// </summary>
    private static async Task<IHost> StartShippedSettingsHostAsync(CollectingLoggerProvider logs)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        var isolated = TelemetryTestSettings.Isolated();
        isolated.Remove(TelemetryTestSettings.LlmEmbeddingModel);
        builder.Configuration.AddInMemoryCollection(isolated);
        builder.Services.AddSingleton<IIngestionJob>(new NoOpIngestionJob());
        LlmHost.IsolateIngestionOptions(builder.Services);
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    // ---- M1-T11 AC2: the complete body is checked against the step's input limit ----------------------

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task ARequestWhoseMessageTextFitsButWhoseBodyWithTheSchemaDoesNotIsRefusedBeforeSending(string step)
    {
        var sentinel = Sentinel("message");
        var text = $"offer text {sentinel}";
        var format = step == LlmSteps.Extraction ? ExtractedOfferParser.ResponseFormat : RankingAnswerParser.ResponseFormat;
        var section = step == LlmSteps.Extraction ? "Extraction" : "Ranking";
        var limit = System.Text.Encoding.UTF8.GetByteCount(text) + 200;
        await using var host = await LlmHost.StartAsync(new()
        {
            [$"Llm:Limits:{section}:MaxInputTokens"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

        var error = await Assert.ThrowsAsync<LlmInputTooLargeException>(() =>
            host.Chat(step).GetResponseAsync([new ChatMessage(ChatRole.User, text)], new ChatOptions { ResponseFormat = format }));

        Assert.Equal(step, error.Step);
        Assert.Equal($"Llm:Limits:{section}:MaxInputTokens", error.Setting);
        Assert.Contains(step, error.Message, StringComparison.Ordinal);
        Assert.Contains($"Llm:Limits:{section}:MaxInputTokens", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(sentinel);
    }

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task ARequestWithoutTheSchemaUnderTheSameLimitIsSent(string step)
    {
        var text = "offer text";
        var section = step == LlmSteps.Extraction ? "Extraction" : "Ranking";
        await using var host = await LlmHost.StartAsync(new() { [$"Llm:Limits:{section}:MaxInputTokens"] = "400" });

        await host.Chat(step).GetResponseAsync([new ChatMessage(ChatRole.User, text)]);

        var request = Assert.Single(host.Requests);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(request.Body) <= 400);
    }

    [Theory]
    [InlineData("Llm:Limits:Extraction:MaxInputTokens", "0")]
    [InlineData("Llm:Limits:Extraction:MaxOutputTokens", "-1")]
    [InlineData("Llm:Limits:Ranking:MaxInputTokens", "lots")]
    [InlineData("Llm:Limits:Ranking:MaxOutputTokens", "0")]
    [InlineData("Llm:Limits:Embeddings:MaxInputTokens", "0")]
    [InlineData("Llm:Limits:Embeddings:MaxBatchSize", "0")]
    [InlineData("Llm:Limits:Embeddings:MaxBatchSize", "99999999999")]
    [InlineData("Llm:Limits:Extraction:MaxInputTokens", "")]
    [InlineData("Llm:Limits:Extraction:MaxOutputTokens", " ")]
    [InlineData("Llm:Limits:Ranking:MaxInputTokens", "")]
    [InlineData("Llm:Limits:Ranking:MaxOutputTokens", "  ")]
    [InlineData("Llm:Limits:Embeddings:MaxInputTokens", "")]
    [InlineData("Llm:Limits:Embeddings:MaxBatchSize", " ")]
    public async Task ALimitBelowOneMalformedOrExplicitlyBlankThrowsNotConfiguredNamingTheSettingAndSendsNothing(string setting, string value)
    {
        await using var host = await LlmHost.StartAsync(new() { [setting] = value });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => setting.Contains("Embeddings", StringComparison.Ordinal)
            ? host.Embeddings.GenerateAsync(["text"])
            : host.Chat(setting.Contains("Extraction", StringComparison.Ordinal) ? LlmSteps.Extraction : LlmSteps.Ranking).GetResponseAsync("hello"));

        Assert.Equal(setting, error.Setting);
        if (value.Trim().Length > 0)
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }

        Assert.Empty(host.Requests);
    }

    // ---- M1-T11 AC3: max_tokens on every chat call ---------------------------------------------------

    [Theory]
    [InlineData("extraction", null, null, 4096)]
    [InlineData("ranking", null, null, 2048)]
    [InlineData("extraction", "500", null, 500)]
    [InlineData("ranking", "300", null, 300)]
    [InlineData("extraction", null, 100, 100)]
    [InlineData("ranking", null, 100, 100)]
    [InlineData("extraction", null, 100000, 4096)]
    [InlineData("ranking", "300", 1000, 300)]
    public async Task EveryChatBodyCarriesMaxTokensAtTheStepsCapOrALowerOneFromTheCaller(string step, string? configured, int? requested, int expected)
    {
        var section = step == LlmSteps.Extraction ? "Extraction" : "Ranking";
        var overrides = new Dictionary<string, string?>();
        if (configured is not null)
        {
            overrides[$"Llm:Limits:{section}:MaxOutputTokens"] = configured;
        }

        await using var host = await LlmHost.StartAsync(overrides.Count == 0 ? null : overrides);

        await host.Chat(step).GetResponseAsync("hello", new ChatOptions { MaxOutputTokens = requested });

        var body = Body(Assert.Single(host.Requests));
        Assert.Equal(expected, body.GetProperty("max_tokens").GetInt32());
        Assert.False(body.TryGetProperty("max_completion_tokens", out _));
    }

    // ---- M1-T11 AC5, AC12: embedding batches are split, in order, with summed cost --------------------

    [Fact]
    public async Task TenInputsWithBatchSizeFourAreSentAsFourFourAndTwoInOrderWithTheCostsSummed()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Limits:Embeddings:MaxBatchSize"] = "4" });
        host.Handler.Respond = EmbeddingPerInput;
        var inputs = Enumerable.Range(0, 10).Select(i => $"input-{i}").ToList();

        var result = await host.Embeddings.GenerateAsync(inputs);

        var requests = host.Requests;
        Assert.Equal(3, requests.Count);
        Assert.All(requests, r => Assert.Equal("https://openrouter.ai/api/v1/embeddings", r.Uri?.AbsoluteUri));
        Assert.Equal([4, 4, 2], requests.Select(r => Body(r).GetProperty("input").GetArrayLength()));
        Assert.Equal(
            inputs,
            requests.SelectMany(r => Body(r).GetProperty("input").EnumerateArray().Select(e => e.GetString())));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (float)i), result.Select(e => e.Vector.Span[0]));
        Assert.NotNull(result.AdditionalProperties);
        var cost = Assert.IsType<double>(result.AdditionalProperties[LlmUsage.CostKey]);
        Assert.Equal(0.004 + 0.004 + 0.002, cost, 12);
    }

    [Fact]
    public async Task EachSplitEmbeddingRequestHasItsOwnSpanWithItsReportedCost()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Limits:Embeddings:MaxBatchSize"] = "4" });
        host.Handler.Respond = EmbeddingPerInput;

        await host.Embeddings.GenerateAsync(Enumerable.Range(0, 10).Select(i => $"input-{i}"));

        var spans = host.JobRadarSpans().Where(s => s.Tag("gen_ai.operation.name") == "embeddings").ToList();
        Assert.Equal(3, spans.Count);
        Assert.Equal([0.004, 0.004, 0.002], spans.Select(s => Assert.IsType<double>(s.Activity.GetTagItem("gen_ai.usage.cost"))).Order().Reverse());
    }

    // ---- M1-T11 AC6: an oversized embedding input is refused --------------------------------------------

    [Fact]
    public async Task AnEmbeddingInputOverTheLimitIsRefusedBeforeAnyRequestOfTheCall()
    {
        var sentinel = Sentinel("input");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Limits:Embeddings:MaxInputTokens"] = "100" });
        var oversized = sentinel + new string('x', 101);

        var error = await Assert.ThrowsAsync<LlmInputTooLargeException>(() => host.Embeddings.GenerateAsync(["small", oversized]));

        Assert.Equal("embeddings", error.Step);
        Assert.Equal("Llm:Limits:Embeddings:MaxInputTokens", error.Setting);
        Assert.DoesNotContain(sentinel, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task AnEmbeddingInputOfExactlyTheLimitInUtf8BytesIsSent()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Limits:Embeddings:MaxInputTokens"] = "10" });

        await host.Embeddings.GenerateAsync(["ąąąąą"]);

        Assert.Single(host.Requests);
        await Assert.ThrowsAsync<LlmInputTooLargeException>(() => host.Embeddings.GenerateAsync(["ąąąąąa"]));
        Assert.Single(host.Requests);
    }

    /// <summary>Answers an embeddings request with one vector per input, [n] for an input ending in n, and a cost of 0.001 per input.</summary>
    private static HttpResponseMessage EmbeddingPerInput(RecordedLlmRequest request)
    {
        var inputs = Body(request).GetProperty("input").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToList();
        var data = string.Join(',', inputs.Select((input, i) =>
        {
            var digits = new string(input.Reverse().TakeWhile(char.IsAsciiDigit).Reverse().ToArray());
            var value = digits.Length == 0 ? 0 : int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
            return $"{{\"object\":\"embedding\",\"index\":{i},\"embedding\":[{value}]}}";
        }));
        var cost = (0.001 * inputs.Count).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        return RecordingHttpHandler.Json(
            HttpStatusCode.OK,
            $"{{\"object\":\"list\",\"model\":\"fake/embed\",\"data\":[{data}],\"usage\":{{\"prompt_tokens\":{inputs.Count},\"total_tokens\":{inputs.Count},\"cost\":{cost}}}}}");
    }

    // ---- M1-T4 AC6: the screening step's model, privacy policy and limits ------------------------------

    [Fact]
    public async Task AMarkedScreeningRequestUsesTheScreeningModelWithZdrAndDenyAndNotTheMarker()
    {
        await using var host = await LlmHost.StartAsync();

        await host.Chat(LlmSteps.Screening).GetResponseAsync("hello", new ChatOptions().WithProfileData());

        var request = Assert.Single(host.Requests);
        Assert.Equal(ScreenModel, Body(request).GetProperty("model").GetString());
        AssertPrivacyPolicy(request);
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 256)]
    [InlineData("50", 50)]
    public async Task AScreeningBodyCarriesMaxTokensAtTheScreeningCap(string? configured, int expected)
    {
        var overrides = new Dictionary<string, string?>();
        if (configured is not null)
        {
            overrides["Llm:Limits:Screening:MaxOutputTokens"] = configured;
        }

        await using var host = await LlmHost.StartAsync(overrides.Count == 0 ? null : overrides);

        await host.Chat(LlmSteps.Screening).GetResponseAsync("hello", new ChatOptions().WithProfileData());

        var body = Body(Assert.Single(host.Requests));
        Assert.Equal(expected, body.GetProperty("max_tokens").GetInt32());
        Assert.False(body.TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public async Task AScreeningBodyOverTheScreeningInputLimitIsRefusedNamingTheSettingAndNothingIsSent()
    {
        var sentinel = Sentinel("screen");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Limits:Screening:MaxInputTokens"] = "100" });

        var error = await Assert.ThrowsAsync<LlmInputTooLargeException>(() =>
            host.Chat(LlmSteps.Screening).GetResponseAsync(
                [new ChatMessage(ChatRole.User, $"offer text {sentinel}")],
                new ChatOptions { ResponseFormat = ScreeningAnswerParser.ResponseFormat }.WithProfileData()));

        Assert.Equal(LlmSteps.Screening, error.Step);
        Assert.Equal("Llm:Limits:Screening:MaxInputTokens", error.Setting);
        Assert.Contains("Llm:Limits:Screening:MaxInputTokens", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(sentinel);
    }

    [Theory]
    [InlineData("Llm:Limits:Screening:MaxInputTokens", "")]
    [InlineData("Llm:Limits:Screening:MaxInputTokens", "0")]
    [InlineData("Llm:Limits:Screening:MaxInputTokens", "lots")]
    [InlineData("Llm:Limits:Screening:MaxOutputTokens", " ")]
    [InlineData("Llm:Limits:Screening:MaxOutputTokens", "-1")]
    public async Task AnInvalidScreeningLimitThrowsNotConfiguredNamingTheSettingAndSendsNothing(string setting, string value)
    {
        await using var host = await LlmHost.StartAsync(new() { [setting] = value });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.Screening).GetResponseAsync("hello", new ChatOptions().WithProfileData()));

        Assert.Equal(setting, error.Setting);
        if (value.Trim().Length > 0)
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }

        Assert.Empty(host.Requests);
    }

    // ---- #179: the tailoring step -------------------------------------------------------------------

    [Fact]
    public async Task AMarkedTailoringRequestUsesTheTailoringModelWithZdrAndDenyAndNotTheMarker()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:BaseUrl"] = "https://llm.example.test/v1" });

        await host.Chat(LlmSteps.Tailoring).GetResponseAsync("Synthetic CV: built a demo inventory app", new ChatOptions().WithProfileData());

        var request = Assert.Single(host.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://llm.example.test/v1/chat/completions", request.Uri?.AbsoluteUri);
        Assert.Equal(TailorModel, Body(request).GetProperty("model").GetString());
        AssertPrivacyPolicy(request);
        Assert.True(Body(request).GetProperty("usage").GetProperty("include").GetBoolean());
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, 4096)]
    [InlineData("50", null, 50)]
    [InlineData("50", 999, 50)]
    [InlineData(null, 100, 100)]
    public async Task ATailoringBodyCarriesMaxTokensAtTheTailoringCapOrALowerOneFromTheCaller(string? configured, int? requested, int expected)
    {
        await using var host = await LlmHost.StartAsync(configured is null ? null : new() { ["Llm:Limits:Tailoring:MaxOutputTokens"] = configured });

        await host.Chat(LlmSteps.Tailoring).GetResponseAsync("Synthetic CV", new ChatOptions { MaxOutputTokens = requested }.WithProfileData());

        var body = Body(Assert.Single(host.Requests));
        Assert.Equal(expected, body.GetProperty("max_tokens").GetInt32());
        Assert.False(body.TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public async Task ATailoringBodyOverTheTailoringInputLimitIsRefusedNamingTheSettingAndNothingIsSent()
    {
        var cv = Sentinel("cv");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Limits:Tailoring:MaxInputTokens"] = "100" });

        var error = await Assert.ThrowsAsync<LlmInputTooLargeException>(() =>
            host.Chat(LlmSteps.Tailoring).GetResponseAsync($"Synthetic CV {cv}", new ChatOptions().WithProfileData()));

        Assert.Equal(LlmSteps.Tailoring, error.Step);
        Assert.Equal("Llm:Limits:Tailoring:MaxInputTokens", error.Setting);
        Assert.DoesNotContain(cv, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(cv);
    }

    [Theory]
    [InlineData("Llm:Limits:Tailoring:MaxInputTokens", "")]
    [InlineData("Llm:Limits:Tailoring:MaxInputTokens", "0")]
    [InlineData("Llm:Limits:Tailoring:MaxInputTokens", "-1")]
    [InlineData("Llm:Limits:Tailoring:MaxInputTokens", "lots")]
    [InlineData("Llm:Limits:Tailoring:MaxOutputTokens", " ")]
    [InlineData("Llm:Limits:Tailoring:MaxOutputTokens", "0")]
    [InlineData("Llm:Limits:Tailoring:MaxOutputTokens", "-1")]
    [InlineData("Llm:Limits:Tailoring:MaxOutputTokens", "many")]
    public async Task AnInvalidTailoringLimitThrowsNotConfiguredNamingTheSettingAndSendsNothing(string setting, string value)
    {
        await using var host = await LlmHost.StartAsync(new() { [setting] = value });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.Tailoring).GetResponseAsync("Synthetic CV", new ChatOptions().WithProfileData()));

        Assert.Equal(setting, error.Setting);
        if (!string.IsNullOrWhiteSpace(value))
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }

        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnmarkedTailoringRequestIsRefusedBeforeSending(bool withOptions)
    {
        var cv = Sentinel("cv");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Chat(LlmSteps.Tailoring).GetResponseAsync($"Synthetic CV {cv}", withOptions ? new ChatOptions() : null));

        Assert.Contains(LlmSteps.Tailoring, error.Message, StringComparison.Ordinal);
        Assert.Contains(LlmProfileData.MarkerKey, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(cv, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(cv);
    }

    [Fact]
    public async Task ABlankTailoringModelThrowsNamingItsSettingAndSendsNothing()
    {
        var cv = Sentinel("cv");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:Tailoring:Model"] = string.Empty });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.Tailoring).GetResponseAsync($"Synthetic CV {cv}", new ChatOptions().WithProfileData()));

        Assert.Equal("Llm:Steps:Tailoring:Model", error.Setting);
        Assert.Contains("Llm:Steps:Tailoring:Model", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(cv, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(cv);
    }

    [Fact]
    public async Task WithoutKeyATailoringCallThrowsNamingTheKeySettingAndSendsNothing()
    {
        var cv = Sentinel("cv");
        await using var host = await LlmHost.StartAsync(key: null);

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.Tailoring).GetResponseAsync($"Synthetic CV {cv}", new ChatOptions().WithProfileData()));

        Assert.Equal("Llm:ApiKey", error.Setting);
        Assert.Contains("Llm:ApiKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(cv, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(cv);
    }

    [Fact]
    public async Task ATailoringCallReportsUsageAndCostWithoutContent()
    {
        var cv = Sentinel("cv");
        var completion = Sentinel("completion");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(
            HttpStatusCode.OK,
            RecordingHttpHandler.ChatJson(completion, """{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150,"cost":0.00042}"""));

        var response = await host.Chat(LlmSteps.Tailoring).GetResponseAsync($"Synthetic CV {cv}", new ChatOptions().WithProfileData());

        Assert.Equal(completion, response.Text);
        var span = Assert.Single(host.JobRadarSpans());
        Assert.Equal("chat", span.Tag("gen_ai.operation.name"));
        Assert.Equal(TailorModel, span.Tag("gen_ai.request.model"));
        Assert.Equal(120L, span.Activity.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(30L, span.Activity.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal(0.00042, span.Activity.GetTagItem("gen_ai.usage.cost"));
        Assert.NotNull(response.AdditionalProperties);
        Assert.Equal(0.00042, response.AdditionalProperties[LlmUsage.CostKey]);
        host.AssertNowhere(cv, completion);
    }

    [Fact]
    public async Task ATailoringHttpErrorNamesTheStatusAndLeaksNoBody()
    {
        var cv = Sentinel("cv");
        await using var host = await LlmHost.StartAsync();
        host.AssertTraceProbesCaptured();
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"bad cv " + cv + "\"}}");

        var error = await Assert.ThrowsAsync<LlmRequestFailedException>(() =>
            host.Chat(LlmSteps.Tailoring).GetResponseAsync($"Synthetic CV {cv}", new ChatOptions().WithProfileData()));

        AssertFailedWithoutSentinel(host, error, "chat", cv);
    }

    // ---- #140 AC10: the application helper step ---------------------------------------------------------

    [Fact]
    public async Task AMarkedApplicationHelperRequestUsesItsOwnModelWithZdrAndDeny()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:ApplicationHelper:Model"] = "test/helper" });

        await host.Chat(LlmSteps.ApplicationHelper).GetResponseAsync("Synthetic material chunk", new ChatOptions().WithProfileData());

        var request = Assert.Single(host.Requests);
        Assert.Equal("test/helper", Body(request).GetProperty("model").GetString());
        Assert.Equal(4096, Body(request).GetProperty("max_tokens").GetInt32());
        AssertPrivacyPolicy(request);
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnmarkedApplicationHelperRequestIsRefusedBeforeSending(bool withOptions)
    {
        var material = Sentinel("material");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:ApplicationHelper:Model"] = "test/helper" });

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Chat(LlmSteps.ApplicationHelper).GetResponseAsync($"Synthetic material {material}", withOptions ? new ChatOptions() : null));

        Assert.Contains(LlmSteps.ApplicationHelper, error.Message, StringComparison.Ordinal);
        Assert.Contains(LlmProfileData.MarkerKey, error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(material);
    }

    [Fact]
    public async Task ABlankApplicationHelperModelThrowsNamingItsSettingAndSendsNothing()
    {
        var material = Sentinel("material");
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:ApplicationHelper:Model"] = " " });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.ApplicationHelper).GetResponseAsync($"Synthetic material {material}", new ChatOptions().WithProfileData()));

        Assert.Equal("Llm:Steps:ApplicationHelper:Model", error.Setting);
        Assert.Contains("Llm:Steps:ApplicationHelper:Model", error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        host.AssertNowhere(material);
    }

    // ---- #238 AC6, AC7: the source-filter step ---------------------------------------------------------

    private const string SourceFilterModel = "test/source-filter";
    private const string SourceFilterText = "tylko zdalnie, remote zarobki na b2b od 100zł/h";

    private static SourceFilterParser SourceFilterParserOf(LlmHost host) =>
        new(host.Chat(LlmSteps.SourceFilter), new EmbeddedOnlyPrompts());

    [Fact]
    public async Task TheSourceFilterParserSendsOneMarkedStructuredRequestToTheConfiguredModelWithinTheOutputCap()
    {
        await using var host = await LlmHost.StartAsync(new()
        {
            ["Llm:Steps:SourceFilter:Model"] = SourceFilterModel,
            ["Llm:Limits:SourceFilter:MaxOutputTokens"] = "300",
        });
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson("""{"criteria":[],"unusable":[]}""", null));

        var result = await SourceFilterParserOf(host).ParseAsync(SourceFilterText, OfferSource.BoardKind, AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        var request = Assert.Single(host.Requests);
        var body = Body(request);
        Assert.Equal(SourceFilterModel, body.GetProperty("model").GetString());
        AssertPrivacyPolicy(request);
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
        Assert.Equal("json_schema", body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.True(body.GetProperty("max_tokens").GetInt32() <= 300);
    }

    [Fact]
    public async Task TheSourceFilterStepDefaultsToItsOwnOutputCap()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:SourceFilter:Model"] = SourceFilterModel });

        await host.Chat(LlmSteps.SourceFilter).GetResponseAsync("hello", new ChatOptions().WithProfileData());

        Assert.Equal(1024, Body(Assert.Single(host.Requests)).GetProperty("max_tokens").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnmarkedSourceFilterRequestIsRefusedBeforeSending(bool withOptions)
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:SourceFilter:Model"] = SourceFilterModel });

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Chat(LlmSteps.SourceFilter).GetResponseAsync("hello", withOptions ? new ChatOptions() : null));

        Assert.Contains(LlmSteps.SourceFilter, error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task ABlankSourceFilterModelThrowsNamingItsSettingAndTheParserReturnsNotConfiguredWithoutARequest()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:SourceFilter:Model"] = " " });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.SourceFilter).GetResponseAsync("hello", new ChatOptions().WithProfileData()));
        var result = await SourceFilterParserOf(host).ParseAsync(SourceFilterText, OfferSource.BoardKind, AppLanguage.Pl, CancellationToken.None);

        Assert.Equal("Llm:Steps:SourceFilter:Model", error.Setting);
        Assert.Contains("Llm:Steps:SourceFilter:Model", error.Message, StringComparison.Ordinal);
        Assert.Equal(SourceFilterFailures.NotConfigured, result.FailureReason);
        Assert.Null(result.Criteria);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task ASourceFilterBodyOverTheInputLimitIsNotSentAndTheParserReturnsInputTooLarge()
    {
        await using var host = await LlmHost.StartAsync(new()
        {
            ["Llm:Steps:SourceFilter:Model"] = SourceFilterModel,
            ["Llm:Limits:SourceFilter:MaxInputTokens"] = "100",
        });

        var error = await Assert.ThrowsAsync<LlmInputTooLargeException>(() =>
            host.Chat(LlmSteps.SourceFilter).GetResponseAsync(SourceFilterText, new ChatOptions().WithProfileData()));
        var result = await SourceFilterParserOf(host).ParseAsync(SourceFilterText, OfferSource.BoardKind, AppLanguage.Pl, CancellationToken.None);

        Assert.Equal("Llm:Limits:SourceFilter:MaxInputTokens", error.Setting);
        Assert.Equal(SourceFilterFailures.InputTooLarge, result.FailureReason);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task AFailedSourceFilterCallIsNotRetriedAndTheParserReturnsRequestFailed()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:SourceFilter:Model"] = SourceFilterModel });
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}");

        var result = await SourceFilterParserOf(host).ParseAsync(SourceFilterText, OfferSource.BoardKind, AppLanguage.Pl, CancellationToken.None);

        Assert.Equal(SourceFilterFailures.RequestFailed, result.FailureReason);
        Assert.Single(host.Requests);
    }

    // ---- #264 AC15: the board-setup step ------------------------------------------------------------------

    private const string BoardSetupModel = "test/board-setup";
    private static readonly Uri BoardAddress = new("https://jobs.example.test/");

    private static BoardSetupAnalyzer BoardSetupAnalyzerOf(LlmHost host) =>
        new(host.Chat(LlmSteps.BoardSetup), new EmbeddedOnlyPrompts(), "JobRadarTest/1.0", _ => new OnePageFetcher());

    private static SourceCriteria BoardCriteria { get; } = new([new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work")]);

    [Fact]
    public async Task TheBoardSetupAnalyzerSendsAMarkedStructuredRequestToTheConfiguredModelWithinTheOutputCap()
    {
        await using var host = await LlmHost.StartAsync(new()
        {
            ["Llm:Steps:BoardSetup:Model"] = BoardSetupModel,
            ["Llm:Limits:BoardSetup:MaxOutputTokens"] = "700",
        });
        host.Handler.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson("""{"outcome":"no_offers","plan":null,"open_url":null,"open_kind":null}""", null));

        var result = await BoardSetupAnalyzerOf(host).AnalyzeAsync(BoardAddress, BoardCriteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.NoListingFound, result.RefusalCode);
        var request = Assert.Single(host.Requests);
        var body = Body(request);
        Assert.Equal(BoardSetupModel, body.GetProperty("model").GetString());
        AssertPrivacyPolicy(request);
        Assert.DoesNotContain(LlmProfileData.MarkerKey, request.Body, StringComparison.Ordinal);
        Assert.Equal("json_schema", body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.True(body.GetProperty("max_tokens").GetInt32() <= 700);
    }

    [Fact]
    public async Task TheBoardSetupStepDefaultsToItsOwnOutputCap()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:BoardSetup:Model"] = BoardSetupModel });

        await host.Chat(LlmSteps.BoardSetup).GetResponseAsync("hello", new ChatOptions().WithProfileData());

        Assert.Equal(LlmLimits.BoardSetup.MaxOutputTokens, Body(Assert.Single(host.Requests)).GetProperty("max_tokens").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnmarkedBoardSetupRequestIsRefusedBeforeSending(bool withOptions)
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:BoardSetup:Model"] = BoardSetupModel });

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Chat(LlmSteps.BoardSetup).GetResponseAsync("hello", withOptions ? new ChatOptions() : null));

        Assert.Contains(LlmSteps.BoardSetup, error.Message, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task ABlankBoardSetupModelGivesSetupFailedWithoutARequest()
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:BoardSetup:Model"] = " " });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() =>
            host.Chat(LlmSteps.BoardSetup).GetResponseAsync("hello", new ChatOptions().WithProfileData()));
        var result = await BoardSetupAnalyzerOf(host).AnalyzeAsync(BoardAddress, BoardCriteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Equal("Llm:Steps:BoardSetup:Model", error.Setting);
        Assert.Equal(BoardSetupRefusals.SetupFailed, result.RefusalCode);
        Assert.Null(result.Plan);
        Assert.Empty(host.Requests);
    }

    private sealed class OnePageFetcher : IPublicSourceFetcher
    {
        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken) => uri.AbsolutePath == "/"
            ? Task.FromResult("<html><body>Offers</body></html>")
            : throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 404);

        public void Dispose()
        {
        }
    }

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }

    // ---- #422: reasoning off per step, only for models the models list marks as supporting it ---------

    private const string ModelsUrl = "https://openrouter.ai/api/v1/models";

    private static string ModelsList(params (string Id, string[] Parameters)[] models) =>
        JsonSerializer.Serialize(new { data = models.Select(m => new { id = m.Id, name = m.Id, supported_parameters = m.Parameters }) });

    private static Func<RecordedLlmRequest, HttpResponseMessage> AnswerModelsWith(Func<HttpResponseMessage> models) =>
        request => request.Uri?.AbsolutePath.EndsWith("/models", StringComparison.Ordinal) == true
            ? models()
            : RecordingHttpHandler.DefaultResponse(request);

    private static List<RecordedLlmRequest> ModelsRequests(LlmHost host) =>
        host.Handler.Requests.Where(r => r.Uri?.AbsoluteUri == ModelsUrl).ToList();

    private static List<RecordedLlmRequest> ChatRequests(LlmHost host) =>
        host.Handler.Requests.Where(r => r.Uri?.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) == true).ToList();

    [Fact]
    public async Task AnExtractionCallSendsReasoningOffWhenTheModelsListMarksTheModelAsSupportingIt()
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = AnswerModelsWith(() => RecordingHttpHandler.Json(
            HttpStatusCode.OK, ModelsList((ExtractModel, ["max_tokens", "reasoning"]), (RankModel, ["reasoning"]))));

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello", new ChatOptions().WithProfileData());

        var models = Assert.Single(ModelsRequests(host));
        Assert.Equal(HttpMethod.Get, models.Method);
        Assert.Null(models.Authorization);
        var body = Body(Assert.Single(ChatRequests(host)));
        Assert.Equal("""{"effort":"none"}""", body.GetProperty("reasoning").GetRawText());
        Assert.Equal(ExtractModel, body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("usage").GetProperty("include").GetBoolean());
        Assert.Equal(4096, body.GetProperty("max_tokens").GetInt32());
        Assert.True(body.GetProperty("provider").GetProperty("zdr").GetBoolean());
    }

    [Fact]
    public async Task TwoExtractionCallsReadTheModelsListOnceAndBothSendReasoningOff()
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = AnswerModelsWith(() => RecordingHttpHandler.Json(HttpStatusCode.OK, ModelsList((ExtractModel, ["reasoning"]))));

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("first");
        await host.Chat(LlmSteps.Extraction).GetResponseAsync("second");

        Assert.Single(ModelsRequests(host));
        var chats = ChatRequests(host);
        Assert.Equal(2, chats.Count);
        Assert.All(chats, chat => Assert.Equal("none", Body(chat).GetProperty("reasoning").GetProperty("effort").GetString()));
    }

    [Fact]
    public async Task AStepWithoutTheReasoningSettingSendsNoReasoningFieldAndReadsNoModelsList()
    {
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = AnswerModelsWith(() => RecordingHttpHandler.Json(HttpStatusCode.OK, ModelsList((RankModel, ["reasoning"]))));

        await host.Chat(LlmSteps.Ranking).GetResponseAsync("hello");

        var request = Assert.Single(host.Handler.Requests);
        var body = Body(request);
        Assert.False(body.TryGetProperty("reasoning", out _));
        Assert.Equal(
            ["max_tokens", "messages", "model", "usage"],
            body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    public static TheoryData<string> UnconfirmedLookups() => new()
    {
        "model-missing", "no-reasoning-parameter", "http-500", "not-json", "wrong-shape", "transport-exception", "timeout",
    };

    [Theory]
    [MemberData(nameof(UnconfirmedLookups))]
    public async Task AnExtractionCallSendsNoReasoningFieldWhenSupportIsNotConfirmed(string lookup)
    {
        await using var host = await LlmHost.StartAsync(modelsTimeout: TimeSpan.FromMilliseconds(300));
        host.Handler.Respond = AnswerModelsWith(lookup switch
        {
            "model-missing" => () => RecordingHttpHandler.Json(HttpStatusCode.OK, ModelsList((RankModel, ["reasoning"]))),
            "no-reasoning-parameter" => () => RecordingHttpHandler.Json(HttpStatusCode.OK, ModelsList((ExtractModel, ["max_tokens", "include_reasoning"]))),
            "http-500" => () => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}"),
            "not-json" => () => RecordingHttpHandler.Json(HttpStatusCode.OK, "<html>not json</html>"),
            "wrong-shape" => () => RecordingHttpHandler.Json(HttpStatusCode.OK, """{"data":"nope"}"""),
            "transport-exception" => () => throw new HttpRequestException("connection refused"),
            _ => () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) },
        });

        var response = await host.Chat(LlmSteps.Extraction).GetResponseAsync("hello");

        Assert.Equal("fake completion", response.Text);
        Assert.Single(ModelsRequests(host));
        Assert.False(Body(Assert.Single(ChatRequests(host))).TryGetProperty("reasoning", out _));
    }

    [Theory]
    [InlineData("no")]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AReasoningValueOtherThanOffFailsTheCallBeforeSending(string value)
    {
        await using var host = await LlmHost.StartAsync(new() { ["Llm:Steps:Extraction:Reasoning"] = value });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => host.Chat(LlmSteps.Extraction).GetResponseAsync("hello"));

        Assert.Equal("Llm:Steps:Extraction:Reasoning", error.Setting);
        Assert.Equal("LLM access is not configured: Llm:Steps:Extraction:Reasoning must be off or absent.", error.Message);

        Assert.Empty(host.Handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheModelsLookupIsLoggedWithoutItsBody(bool succeeds)
    {
        var sentinel = Sentinel("models");
        await using var host = await LlmHost.StartAsync();
        host.Handler.Respond = AnswerModelsWith(() => succeeds
            ? RecordingHttpHandler.Json(HttpStatusCode.OK, ModelsList((ExtractModel, ["reasoning"]), (sentinel, ["reasoning"])))
            : RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":\"" + sentinel + "\"}"));

        await host.Chat(LlmSteps.Extraction).GetResponseAsync("prompt " + sentinel);
        await host.StopAsync();

        var status = succeeds ? "200" : "500";
        Assert.Contains(host.Logs.Entries, e => e.Message.StartsWith($"OpenRouter GET /api/v1/models answered {status} after", StringComparison.Ordinal));
        host.AssertNowhere(sentinel);
    }

    [Fact]
    public void TheShippedSettingsSwitchReasoningOffForTheFourShortStepsOnly()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "JobRadar.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("JobRadar.slnx not found");
        }

        foreach (var host in new[] { "JobRadar.Worker", "JobRadar.Api" })
        {
            var configuration = new ConfigurationBuilder()
                .AddJsonFile(Path.Combine(root, "src", host, "appsettings.json"), optional: false)
                .Build();
            var options = LlmOptions.FromConfiguration(configuration);

            string[] off = [LlmSteps.Extraction, LlmSteps.Screening, LlmSteps.MarketClassify, LlmSteps.MarketFilters];
            foreach (var step in off)
            {
                Assert.True(options.StepReasoningOff(step), $"{host} {step}");
            }

            foreach (var step in new[]
            {
                LlmSteps.Ranking, LlmSteps.Tailoring, LlmSteps.MarketRerank, LlmSteps.MarketAnswer, LlmSteps.ApplicationHelper,
                LlmSteps.GroundingJudge, LlmSteps.SourceFilter, LlmSteps.BoardSetup, LlmSteps.CriteriaJudge,
            })
            {
                Assert.False(options.StepReasoningOff(step), $"{host} {step}");
                Assert.Null(configuration[LlmOptions.StepReasoningSetting(step)]);
            }

            Assert.Null(configuration["Llm:Steps:MarketClassify:Model"]);
            Assert.Null(configuration["Llm:Steps:MarketFilters:Model"]);
            Assert.Null(configuration.GetSection("Llm:Limits").Value);
            Assert.Empty(configuration.GetSection("Llm:Limits").GetChildren());
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static string Sentinel(string label) => $"{label}-sentinel-{Guid.NewGuid():N}";

    private static JsonElement Body(RecordedLlmRequest request) => JsonDocument.Parse(request.Body).RootElement;

    private static void AssertPrivacyPolicy(RecordedLlmRequest request)
    {
        var provider = Body(request).GetProperty("provider");
        Assert.True(provider.GetProperty("zdr").GetBoolean());
        Assert.Equal("deny", provider.GetProperty("data_collection").GetString());
    }

    private static void AssertFailedWithoutSentinel(LlmHost host, Exception error, string operation, string sentinel)
    {
        Assert.Contains("500", error.Message, StringComparison.Ordinal);
        for (var current = error; current is not null; current = current.InnerException)
        {
            Assert.DoesNotContain(sentinel, current.ToString(), StringComparison.Ordinal);
        }

        var span = Assert.Single(host.JobRadarSpans(), s => s.Tag("gen_ai.operation.name") == operation);
        Assert.Equal(ActivityStatusCode.Error, span.Activity.Status);
        Assert.True(
            string.IsNullOrEmpty(span.Activity.StatusDescription) || span.Activity.StatusDescription == error.GetType().Name,
            $"unexpected status description {span.Activity.StatusDescription}");
        Assert.Single(host.Requests);
        host.AssertNowhere(sentinel);
    }

    /// <summary>
    /// The real worker host over the shipped appsettings.json, with telemetry and LLM settings isolated, the
    /// collector at Trace, a no-op ingestion job (no database), and by default a fixed key and the recording handler.
    /// </summary>
    private sealed class LlmHost : IAsyncDisposable
    {
        /// <summary>Use the production key provider (the Llm__ApiKey environment variable).</summary>
        public const string DefaultProvider = "<default provider>";

        /// <summary>Use a fixed provider with a fresh synthetic key.</summary>
        public const string AnyKey = "<any key>";

        private readonly IHost _host;
        private readonly InMemorySpans _spans;
        private bool _stopped;

        private LlmHost(IHost host, RecordingHttpHandler handler, CollectingLoggerProvider logs, InMemorySpans spans)
        {
            _host = host;
            Handler = handler;
            Logs = logs;
            _spans = spans;
        }

        public RecordingHttpHandler Handler { get; }

        /// <summary>The chat and embedding requests, without the models-list lookup of a step with reasoning off.</summary>
        public List<RecordedLlmRequest> Requests =>
            Handler.Requests.Where(r => r.Uri?.AbsolutePath.EndsWith("/models", StringComparison.Ordinal) != true).ToList();

        public CollectingLoggerProvider Logs { get; }

        public IServiceProvider Services => _host.Services;

        public IEmbeddingGenerator<string, Embedding<float>> Embeddings =>
            Services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

        private static readonly Action<ILogger, Exception?> TraceProbe =
            LoggerMessage.Define(LogLevel.Trace, new EventId(1, "TraceProbe"), "trace probe");

        public static Dictionary<string, string?> Blank() => [];

        public static async Task<LlmHost> StartAsync(
            Dictionary<string, string?>? overrides = null,
            string? key = AnyKey,
            bool fakeHandler = true,
            string[]? args = null,
            TimeSpan? modelsTimeout = null)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Llm:Steps:Extraction:Model"] = ExtractModel,
                ["Llm:Steps:Ranking:Model"] = RankModel,
                ["Llm:Steps:Screening:Model"] = ScreenModel,
                ["Llm:Steps:Tailoring:Model"] = TailorModel,
                ["Llm:Embeddings:Model"] = EmbedModel,
                ["Logging:LogLevel:Default"] = "Trace",
            };
            if (overrides is not null && overrides.Count == 0)
            {
                settings.Remove("Llm:Steps:Extraction:Model");
                settings.Remove("Llm:Steps:Ranking:Model");
                settings.Remove("Llm:Steps:Screening:Model");
                settings.Remove("Llm:Steps:Tailoring:Model");
                settings.Remove("Llm:Embeddings:Model");
            }

            foreach (var (name, value) in overrides ?? [])
            {
                settings[name] = value;
            }

            var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production", .. args ?? []]);
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));

            var handler = new RecordingHttpHandler();
            var logs = new CollectingLoggerProvider();
            var spans = new InMemorySpans();
            builder.Services.AddSingleton<IIngestionJob>(new NoOpIngestionJob());
            IsolateIngestionOptions(builder.Services);
            if (key != DefaultProvider)
            {
                var fixedKey = key == AnyKey ? SyntheticLlmKey.Create("fixed") : key;
                builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(fixedKey));
            }

            if (fakeHandler)
            {
                builder.Services.AddHttpClient("OpenRouter").ConfigurePrimaryHttpMessageHandler(() => handler);
            }

            if (modelsTimeout is { } timeout)
            {
                builder.Services.AddSingleton(provider => new OpenRouterModelCatalog(
                    provider.GetRequiredService<LlmOptions>(),
                    provider.GetRequiredService<IHttpClientFactory>(),
                    TimeProvider.System,
                    timeout));
            }

            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace)
                .AddFilter<CollectingLoggerProvider>(null, LogLevel.Trace);
            spans.AttachTo(builder.Services);

            var host = builder.Build();
            await host.StartAsync();
            return new LlmHost(host, handler, logs, spans);
        }

        /// <summary>
        /// Replaces the binding of the Ingestion section with a fixed, valid configuration and no sources, so
        /// nothing in appsettings, environment variables or user secrets reaches the ingestion binder or validator.
        /// </summary>
        internal static void IsolateIngestionOptions(IServiceCollection services)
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

        public IChatClient Chat(string step) => Services.GetRequiredKeyedService<IChatClient>(step);

        public List<CapturedSpan> JobRadarSpans() =>
            _spans.Spans.Where(s => s.Activity.Source.Name == "JobRadar" && s.Activity.OperationName is not "worker.heartbeat" and not "profile.load").ToList();

        public void AssertTraceProbesCaptured()
        {
            var factory = Services.GetRequiredService<ILoggerFactory>();
            string[] categories =
            [
                "JobRadar.Core.Llm",
                "System.Net.Http.HttpClient.OpenRouter.ClientHandler",
                "System.Net.Http.HttpClient.OpenRouter.LogicalHandler",
            ];
            foreach (var category in categories)
            {
                TraceProbe(factory.CreateLogger(category), null);
            }

            foreach (var category in categories)
            {
                Assert.Contains(Logs.Entries, e => e.Category == category && e.Level == LogLevel.Trace && e.Message == "trace probe");
            }
        }

        public void AssertNoLogContains(params string[] forbidden) =>
            Assert.All(Logs.Entries, entry => Assert.All(entry.AllText(), text =>
                Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal))));

        public void AssertNowhere(params string[] forbidden)
        {
            AssertNoLogContains(forbidden);
            foreach (var span in _spans.Spans)
            {
                var texts = new List<string> { span.Activity.DisplayName, span.Activity.StatusDescription ?? string.Empty };
                texts.AddRange(span.Activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
                foreach (var activityEvent in span.Activity.Events)
                {
                    texts.Add(activityEvent.Name);
                    texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
                }

                Assert.All(texts, text => Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal)));
            }
        }

        public async Task StopAsync()
        {
            if (!_stopped)
            {
                _stopped = true;
                await _host.StopAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _host.Dispose();
        }
    }

    /// <summary>A response body that never arrives: every read waits until it is cancelled.</summary>
    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NoOpIngestionJob : IIngestionJob
    {
        public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new IngestionRunSummary([]));
    }
}
