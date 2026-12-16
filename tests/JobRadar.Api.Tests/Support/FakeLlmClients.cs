using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;

namespace JobRadar.Api.Tests.Support;

/// <summary>A synthetic OpenRouter key built at run time from parts, never a literal in source.</summary>
public static class SyntheticLlmKey
{
    public static string Create(string label) =>
        string.Join('-', "sk", "or", "synthetic", label, Guid.NewGuid().ToString("N"));
}

/// <summary>An <see cref="ILlmApiKeyProvider"/> that returns a fixed value (or nothing).</summary>
public sealed class FixedLlmApiKeyProvider(string? key) : ILlmApiKeyProvider
{
    public string? GetApiKey() => key;
}

/// <summary>One call a fake LLM client received.</summary>
public sealed record FakeLlmCall(IReadOnlyList<string> Inputs, object? Options, bool ProfileData);

/// <summary>
/// One call the <see cref="FakeChatClient"/> received: the messages as sent (roles and all content items),
/// their text as <see cref="Inputs"/>, the options and whether the profile-data marker was set.
/// </summary>
public sealed record FakeChatCall(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, bool ProfileData)
{
    public IReadOnlyList<string> Inputs => Messages.Select(m => m.Text).ToList();
}

/// <summary>
/// A deterministic <see cref="IChatClient"/> for tests: the answer is derived from the messages' text, so the
/// same input always gives the same answer. Records every call; never touches the network.
/// </summary>
public sealed class FakeChatClient : IChatClient
{
    private readonly ConcurrentQueue<FakeChatCall> _calls = new();

    public IReadOnlyCollection<FakeChatCall> Calls => _calls.ToArray();

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var received = messages.ToList();
        var texts = received.Select(m => m.Text).ToList();
        _calls.Enqueue(new FakeChatCall(received, options, options.CarriesProfileData()));
        var answer = "fake-answer-" + FakeHash.Hex(string.Join('\n', texts))[..16];
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The fake chat client does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// A deterministic <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> for tests: a fixed-dimension vector
/// derived from each input's hash. Records every call; never touches the network.
/// </summary>
public sealed class FakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 16;

    private readonly ConcurrentQueue<FakeLlmCall> _calls = new();

    public IReadOnlyCollection<FakeLlmCall> Calls => _calls.ToArray();

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        _calls.Enqueue(new FakeLlmCall(inputs, options, options.CarriesProfileData()));
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(inputs.Select(Vector)));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static Embedding<float> Vector(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var vector = new float[Dimensions];
        for (var i = 0; i < Dimensions; i++)
        {
            vector[i] = (bytes[i * 2] - 128) / 128f;
        }

        return new Embedding<float>(vector);
    }
}

internal static class FakeHash
{
    public static string Hex(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

/// <summary>One request the <see cref="RecordingHttpHandler"/> received.</summary>
public sealed record RecordedLlmRequest(HttpMethod Method, Uri? Uri, string? Authorization, string Body);

/// <summary>
/// The primary handler of the "OpenRouter" HttpClient in tests: records every request and answers with
/// <see cref="Respond"/>, by default canned OpenAI-format JSON for chat completions and embeddings. Never
/// opens a connection.
/// </summary>
public sealed class RecordingHttpHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedLlmRequest> _requests = new();

    public IReadOnlyList<RecordedLlmRequest> Requests => _requests.ToArray();

    /// <summary>Builds the response for a recorded request.</summary>
    public Func<RecordedLlmRequest, HttpResponseMessage> Respond { get; set; } = DefaultResponse;

    public static HttpResponseMessage DefaultResponse(RecordedLlmRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Uri?.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal) == true
            ? Json(HttpStatusCode.OK, EmbeddingJson([0.25f, -0.5f, 0.75f], """{"prompt_tokens":12,"total_tokens":12,"cost":0.00001}"""))
            : Json(HttpStatusCode.OK, ChatJson("fake completion", """{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150,"cost":0.00042}"""));
    }

    /// <summary>An OpenAI chat completion body; <paramref name="usageJson"/> null leaves usage out.</summary>
    public static string ChatJson(string content, string? usageJson) =>
        "{\"id\":\"gen-fake\",\"object\":\"chat.completion\",\"created\":1700000000,\"model\":\"fake/model\","
        + "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":"
        + System.Text.Json.JsonSerializer.Serialize(content)
        + "},\"finish_reason\":\"stop\"}]"
        + (usageJson is null ? string.Empty : ",\"usage\":" + usageJson)
        + "}";

    /// <summary>An OpenAI embeddings body with one vector; <paramref name="usageJson"/> null leaves usage out.</summary>
    public static string EmbeddingJson(IReadOnlyList<float> vector, string? usageJson) =>
        "{\"object\":\"list\",\"model\":\"fake/embed\",\"data\":[{\"object\":\"embedding\",\"index\":0,\"embedding\":["
        + string.Join(',', vector.Select(v => v.ToString("R", CultureInfo.InvariantCulture)))
        + "]}]"
        + (usageJson is null ? string.Empty : ",\"usage\":" + usageJson)
        + "}";

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedLlmRequest(
            request.Method,
            request.RequestUri,
            request.Headers.Authorization?.ToString(),
            body);
        _requests.Enqueue(recorded);
        var response = Respond(recorded);
        response.RequestMessage = request;
        return response;
    }
}
