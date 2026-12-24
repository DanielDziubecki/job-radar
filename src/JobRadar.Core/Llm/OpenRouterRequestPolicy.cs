using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JobRadar.Core.Llm;

/// <summary>What one call through <see cref="OpenRouterChatClient"/> or <see cref="OpenRouterEmbeddingGenerator"/> needs from the pipeline, and what it reports back.</summary>
internal sealed class LlmCallContext(string model, bool profileData, bool includeUsage)
{
    private static readonly AsyncLocal<LlmCallContext?> CurrentCall = new();

    public string Model { get; } = model;

    /// <summary>The chat step whose limits apply, or null for an embedding call (checked per input by the generator).</summary>
    public string? Step { get; init; }

    /// <summary>The largest complete body, in UTF-8 bytes, when <see cref="Step"/> is set.</summary>
    public int MaxInputBytes { get; init; }

    /// <summary>The <c>max_tokens</c> to send (the step's cap, or a lower one from the caller), when <see cref="Step"/> is set.</summary>
    public int MaxOutputTokens { get; init; }

    /// <summary>Whether to send <c>reasoning</c> switched off: set only when the step asks for it and the models list confirms support.</summary>
    public bool ReasoningOff { get; init; }

    public bool ProfileData { get; } = profileData;

    public bool IncludeUsage { get; } = includeUsage;

    public int Requests { get; set; }

    public long? InputTokens { get; set; }

    public long? OutputTokens { get; set; }

    public double? Cost { get; set; }

    /// <summary>The <c>choices[0].finish_reason</c> code of a chat response (for example <c>length</c>), or null.</summary>
    public string? FinishReason { get; set; }

    /// <summary>The <c>usage.completion_tokens_details.reasoning_tokens</c> of a chat response, or null.</summary>
    public long? ReasoningTokens { get; set; }

    public static LlmCallContext? Current => CurrentCall.Value;

    /// <summary>Makes <paramref name="context"/> the current call until the returned scope is disposed.</summary>
    public static IDisposable Enter(LlmCallContext context)
    {
        var previous = CurrentCall.Value;
        CurrentCall.Value = context;
        return new Scope(previous);
    }

    private sealed class Scope(LlmCallContext? previous) : IDisposable
    {
        public void Dispose() => CurrentCall.Value = previous;
    }
}

/// <summary>
/// The last say on every OpenRouter request body and the first look at every response. It pins the JSON
/// <c>model</c> to the configured one, sets or removes the <c>provider</c> privacy policy, asks for usage on
/// chat calls, writes <c>reasoning</c> = <c>{"effort":"none"}</c> when the call has reasoning off, sets a chat call's <c>max_tokens</c> to its effective output cap and refuses (with
/// <see cref="LlmInputTooLargeException"/>, before sending) a chat body larger in UTF-8 bytes than the step's
/// input limit, reads usage, cost, the finish reason and the reasoning tokens from a successful response, and turns any non-2xx answer (including a
/// redirect, which is never followed) into an <see cref="LlmRequestFailedException"/> that names the status
/// and never the body. A request outside a JobRadar call is refused.
/// </summary>
internal sealed class OpenRouterRequestPolicy : PipelinePolicy
{
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
        throw new NotSupportedException("OpenRouter calls are asynchronous only.");

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(message);
        var call = LlmCallContext.Current
            ?? throw new InvalidOperationException("OpenRouter requests are only sent through the JobRadar LLM clients.");
        await RewriteBodyAsync(message.Request, call, message.CancellationToken).ConfigureAwait(false);
        call.Requests++;

        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);

        var response = message.Response
            ?? throw new LlmRequestFailedException(null, "no response");
        if (response.Status is < 200 or > 299)
        {
            throw new LlmRequestFailedException(response.Status, "error status");
        }

        ReadUsage(response, call);
    }

    private static async Task RewriteBodyAsync(PipelineRequest request, LlmCallContext call, CancellationToken cancellationToken)
    {
        if (request.Content is null)
        {
            throw new InvalidOperationException("An OpenRouter request has no body.");
        }

        using var buffer = new MemoryStream();
        await request.Content.WriteToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var body = JsonNode.Parse(buffer.ToArray()) as JsonObject
            ?? throw new InvalidOperationException("An OpenRouter request body is not a JSON object.");

        body["model"] = call.Model;
        body.Remove("provider");
        if (call.ProfileData)
        {
            body["provider"] = new JsonObject
            {
                ["zdr"] = true,
                ["data_collection"] = "deny",
            };
        }

        if (call.IncludeUsage)
        {
            body["usage"] = new JsonObject { ["include"] = true };
        }

        if (call.Step is not null)
        {
            body.Remove("max_completion_tokens");
            body["max_tokens"] = call.MaxOutputTokens;
        }

        if (call.ReasoningOff)
        {
            body["reasoning"] = new JsonObject { ["effort"] = "none" };
        }

        var bytes = BinaryData.FromString(body.ToJsonString());
        if (call.Step is { } limited && bytes.ToMemory().Length > call.MaxInputBytes)
        {
            throw new LlmInputTooLargeException(limited, LlmLimits.MaxInputTokensSetting(limited));
        }

        request.Content = BinaryContent.Create(bytes);
    }

    private static void ReadUsage(PipelineResponse response, LlmCallContext call)
    {
        try
        {
            using var document = JsonDocument.Parse(response.Content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0
                && choices[0].ValueKind == JsonValueKind.Object
                && choices[0].TryGetProperty("finish_reason", out var finish)
                && finish.ValueKind == JsonValueKind.String)
            {
                call.FinishReason = finish.GetString();
            }

            if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            call.InputTokens = Number(usage, "prompt_tokens") is { } input ? (long)input : null;
            call.OutputTokens = Number(usage, "completion_tokens") is { } output ? (long)output : null;
            call.Cost = Number(usage, "cost");
            if (usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                call.ReasoningTokens = Number(details, "reasoning_tokens") is { } reasoning ? (long)reasoning : null;
            }
        }
        catch (JsonException)
        {
            // Usage is best effort: a response the adapter can still read must not fail on it.
        }
    }

    private static double? Number(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : null;
}
