using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using OpenAI;

namespace JobRadar.Core.Llm;

/// <summary>
/// Builds the OpenAI adapter clients for one call: the configured base URL, the key from
/// <see cref="ILlmApiKeyProvider"/>, the named "OpenRouter" <see cref="HttpClient"/>, no retries, no SDK
/// logging, and <see cref="OpenRouterRequestPolicy"/> on every request. Throws
/// <see cref="LlmNotConfiguredException"/> before anything is sent when a setting is missing or invalid.
/// </summary>
internal sealed class OpenRouterConnection(LlmOptions options, ILlmApiKeyProvider keyProvider, IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "OpenRouter";

    public LlmOptions Options { get; } = options;

    public OpenAIClient CreateClient()
    {
        if (Options.ValidateBaseUrl(out var baseUri) is not null || baseUri is null)
        {
            throw new LlmNotConfiguredException(LlmOptions.BaseUrlSetting, "is invalid");
        }

        var key = keyProvider.GetApiKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new LlmNotConfiguredException(
                LlmOptions.ApiKeySetting,
                $"is missing (set the environment variable {EnvironmentLlmApiKeyProvider.VariableName})");
        }

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = baseUri,
            Transport = new HttpClientPipelineTransport(httpClientFactory.CreateClient(HttpClientName)),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            ClientLoggingOptions = new ClientLoggingOptions { EnableLogging = false, EnableMessageContentLogging = false },
        };
        clientOptions.AddPolicy(new OpenRouterRequestPolicy(), PipelinePosition.PerCall);
        return new OpenAIClient(new ApiKeyCredential(key), clientOptions);
    }

    /// <summary>Rejects per-call options that would change the configured model or the privacy policy.</summary>
    public static void RejectOverrides(string configuredModel, string? modelId, AdditionalPropertiesDictionary? properties, bool hasRawFactory, bool chat = false)
    {
        if (chat && properties is not null && properties.Keys.Any(k => string.Equals(k, "reasoning", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("A reasoning entry in AdditionalProperties may not override the step's reasoning setting.", nameof(properties));
        }

        if (modelId is not null && !string.Equals(modelId, configuredModel, StringComparison.Ordinal))
        {
            throw new ArgumentException("ModelId may not override the configured model.", nameof(modelId));
        }

        if (properties is not null && properties.Keys.Any(k => string.Equals(k, "provider", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("A provider entry in AdditionalProperties may not override the privacy policy.", nameof(properties));
        }

        if (hasRawFactory)
        {
            throw new ArgumentException("RawRepresentationFactory may not replace the request options.", nameof(hasRawFactory));
        }
    }

    /// <summary>A copy of <paramref name="properties"/> without the profile-data marker, or null when nothing is left.</summary>
    public static AdditionalPropertiesDictionary? WithoutMarker(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null)
        {
            return null;
        }

        var copy = new AdditionalPropertiesDictionary(properties);
        copy.Remove(LlmProfileData.MarkerKey);
        return copy.Count == 0 ? null : copy;
    }

    /// <summary>Starts the JobRadar span of one call: operation and model only, never content.</summary>
    public static Activity? StartSpan(string operation, string model)
    {
        var activity = JobRadarActivitySources.ActivitySource.StartActivity($"{operation} {model}", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", operation);
        activity?.SetTag("gen_ai.system", "openrouter");
        activity?.SetTag("gen_ai.request.model", model);
        return activity;
    }

    public static void RecordUsage(Activity? activity, LlmCallContext call)
    {
        if (activity is null)
        {
            return;
        }

        if (call.InputTokens is { } input)
        {
            activity.SetTag("gen_ai.usage.input_tokens", input);
        }

        if (call.OutputTokens is { } output)
        {
            activity.SetTag("gen_ai.usage.output_tokens", output);
        }

        if (call.Cost is { } cost)
        {
            activity.SetTag("gen_ai.usage.cost", cost);
        }

        if (call.FinishReason is { } finishReason)
        {
            activity.SetTag("gen_ai.response.finish_reasons", new[] { finishReason });
        }

        if (call.ReasoningTokens is { } reasoning)
        {
            activity.SetTag("gen_ai.usage.reasoning_tokens", reasoning);
        }
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is the caller's own cancellation, which is not a failure. A
    /// cancellation the caller did not request (HttpClient reports its timeout this way) is a failure.
    /// </summary>
    public static bool CanceledByCaller(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    /// <summary>
    /// Marks the span failed with only the exception type name and returns what the caller gets: every failure
    /// of the call (an HTTP error status, a transport error, a timeout, a body that can't be read or decoded)
    /// becomes an <see cref="LlmRequestFailedException"/> carrying only the status or the failure's type name,
    /// never the original message or inner exception, which may hold remote response text. An
    /// <see cref="LlmInputTooLargeException"/> (nothing was sent) passes through as it is.
    /// </summary>
    public static Exception Fail(Activity? activity, Exception exception)
    {
        Exception outward = exception switch
        {
            LlmRequestFailedException own => own,
            LlmInputTooLargeException tooLarge => tooLarge,
            ClientResultException { Status: > 0 } result => new LlmRequestFailedException(result.Status, nameof(ClientResultException)),
            _ => new LlmRequestFailedException(null, exception.GetType().Name),
        };
        activity?.SetStatus(ActivityStatusCode.Error, outward.GetType().Name);
        return outward;
    }
}

/// <summary>
/// The <see cref="IChatClient"/> of one step: the configured model, the privacy marker, usage on the span, and the
/// step's limits (<c>Llm:Limits:{Step}</c>): <c>max_tokens</c> at most MaxOutputTokens, and a complete body over
/// MaxInputTokens UTF-8 bytes refused before sending.
/// </summary>
internal sealed class OpenRouterChatClient(OpenRouterConnection connection, OpenRouterModelCatalog catalog, string step) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var model = connection.Options.StepModel(step);
        var client = connection.CreateClient();
        if (model is null)
        {
            throw new LlmNotConfiguredException(LlmOptions.StepModelSetting(step), "is blank");
        }

        var limits = connection.Options.ChatLimits(step);
        var reasoningOff = connection.Options.StepReasoningOff(step);
        OpenRouterConnection.RejectOverrides(model, options?.ModelId, options?.AdditionalProperties, options?.RawRepresentationFactory is not null, chat: true);
        // After configuration checks, require an explicit mark and use the same value for the wire policy.
        var profileData = options.CarriesProfileData();
        if (step is LlmSteps.Tailoring or LlmSteps.ApplicationHelper or LlmSteps.GroundingJudge or LlmSteps.SourceFilter or LlmSteps.BoardSetup && !profileData)
        {
            throw new ArgumentException(
                $"The {step} step requires WithProfileData() ({LlmProfileData.MarkerKey}).",
                nameof(options));
        }

        var sent = options?.Clone() ?? new ChatOptions();
        sent.ModelId = model;
        sent.AdditionalProperties = OpenRouterConnection.WithoutMarker(sent.AdditionalProperties);
        var maxOutput = Math.Min(sent.MaxOutputTokens is > 0 and var requested ? requested : limits.MaxOutputTokens, limits.MaxOutputTokens);
        sent.MaxOutputTokens = maxOutput;

        var supported = reasoningOff && await catalog.SupportsReasoningAsync(model, cancellationToken).ConfigureAwait(false);
        var call = new LlmCallContext(model, profileData, includeUsage: true)
        {
            Step = step,
            MaxInputBytes = limits.MaxInputTokens,
            MaxOutputTokens = maxOutput,
            ReasoningOff = supported,
        };
        using var activity = OpenRouterConnection.StartSpan("chat", model);
        try
        {
            using var scope = LlmCallContext.Enter(call);
            using var inner = client.GetChatClient(model).AsIChatClient();
            var response = await inner.GetResponseAsync(messages, sent, cancellationToken).ConfigureAwait(false);
            OpenRouterConnection.RecordUsage(activity, call);
            if (call.Cost is { } cost)
            {
                response.AdditionalProperties ??= [];
                response.AdditionalProperties[LlmUsage.CostKey] = cost;
            }

            if (response.FinishReason is null && call.FinishReason is { Length: > 0 } finishReason)
            {
                response.FinishReason = new ChatFinishReason(finishReason);
            }

            if (call.ReasoningTokens is { } reasoning)
            {
                response.AdditionalProperties ??= [];
                response.AdditionalProperties[LlmUsage.ReasoningTokensKey] = reasoning;
            }

            return response;
        }
        catch (Exception exception) when (!OpenRouterConnection.CanceledByCaller(exception, cancellationToken))
        {
            throw OpenRouterConnection.Fail(activity, exception);
        }
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        new UnsupportedStream();

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>Streaming is rejected, so no call path can skip the privacy policy or usage capture.</summary>
internal sealed class UnsupportedStream : IAsyncEnumerable<ChatResponseUpdate>
{
    public IAsyncEnumerator<ChatResponseUpdate> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Streaming LLM responses are not supported.");
}

/// <summary>
/// The embedding generator: the pinned model, the privacy marker, usage on the span. Every input must be at most
/// <c>Llm:Limits:Embeddings:MaxInputTokens</c> UTF-8 bytes, or the call throws <see cref="LlmInputTooLargeException"/>
/// before anything is sent; inputs are sent in requests of at most <c>Llm:Limits:Embeddings:MaxBatchSize</c>, in
/// order, and the reported costs of those requests are summed on the result.
/// </summary>
internal sealed class OpenRouterEmbeddingGenerator(OpenRouterConnection connection) : IEmbeddingGenerator<string, Embedding<float>>
{
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values.ToList();
        var model = connection.Options.EmbeddingModel;
        var client = connection.CreateClient();
        if (model is null)
        {
            throw new LlmNotConfiguredException(LlmOptions.EmbeddingModelSetting, "is blank");
        }

        var limits = connection.Options.EmbeddingLimits();
        OpenRouterConnection.RejectOverrides(model, options?.ModelId, options?.AdditionalProperties, options?.RawRepresentationFactory is not null);
        if (inputs.Any(input => input is null || Encoding.UTF8.GetByteCount(input) > limits.MaxInputTokens))
        {
            throw new LlmInputTooLargeException(LlmInputTooLargeException.EmbeddingsStep, LlmLimits.EmbeddingMaxInputTokensSetting);
        }

        var sent = options?.Clone() ?? new EmbeddingGenerationOptions();
        sent.ModelId = model;
        sent.AdditionalProperties = OpenRouterConnection.WithoutMarker(sent.AdditionalProperties);
        var profileData = options.CarriesProfileData();

        var result = new GeneratedEmbeddings<Embedding<float>>(inputs.Count);
        double? totalCost = null;
        using var inner = client.GetEmbeddingClient(model).AsIEmbeddingGenerator();
        foreach (var batch in inputs.Chunk(limits.MaxBatchSize))
        {
            var call = new LlmCallContext(model, profileData, includeUsage: false);
            using var activity = OpenRouterConnection.StartSpan("embeddings", model);
            try
            {
                using var scope = LlmCallContext.Enter(call);
                var embeddings = await inner.GenerateAsync(batch, sent, cancellationToken).ConfigureAwait(false);
                OpenRouterConnection.RecordUsage(activity, call);
                if (call.Cost is { } cost)
                {
                    totalCost = (totalCost ?? 0d) + cost;
                }

                result.AddRange(embeddings);
            }
            catch (Exception exception) when (!OpenRouterConnection.CanceledByCaller(exception, cancellationToken))
            {
                throw OpenRouterConnection.Fail(activity, exception);
            }
        }

        if (totalCost is { } total)
        {
            result.AdditionalProperties ??= [];
            result.AdditionalProperties[LlmUsage.CostKey] = total;
        }

        return result;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose()
    {
    }
}
