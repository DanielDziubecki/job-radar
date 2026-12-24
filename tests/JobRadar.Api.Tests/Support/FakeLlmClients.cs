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
    public static string ChatJson(string content, string? usageJson, string finishReason = "stop") =>
        "{\"id\":\"gen-fake\",\"object\":\"chat.completion\",\"created\":1700000000,\"model\":\"fake/model\","
        + "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":"
        + System.Text.Json.JsonSerializer.Serialize(content)
        + "},\"finish_reason\":" + System.Text.Json.JsonSerializer.Serialize(finishReason) + "}]"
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

/// <summary>Canned Langfuse prompt-API answers for a fake "Langfuse" handler (M1-T7).</summary>
public static class FakeLangfuse
{
    /// <summary>A text-prompt body as GET /api/public/v2/prompts/{name} returns it.</summary>
    public static HttpResponseMessage TextPrompt(string name, int version, string text) =>
        RecordingHttpHandler.Json(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { name, version, type = "text", prompt = text }));
}

/// <summary>
/// One scripted answer of the <see cref="ScriptedChatClient"/>: a text with an optional reported cost and token usage,
/// or an exception. <see cref="FinishReason"/> and <see cref="ReasoningTokens"/> are put on the response as the OpenRouter
/// client puts them (<c>ChatResponse.FinishReason</c>, <see cref="LlmUsage.ReasoningTokensKey"/>).
/// </summary>
public sealed record ScriptedAnswer(
    string? Text, double? Cost, Exception? Exception, long? InputTokens = null, long? OutputTokens = null,
    ChatFinishReason? FinishReason = null, long? ReasoningTokens = null)
{
    public static ScriptedAnswer Reply(string text, double? cost = null) => new(text, cost, null);

    /// <summary>A reply that ends with <paramref name="finishReason"/> and reports <paramref name="reasoningTokens"/>.</summary>
    public static ScriptedAnswer Finished(string text, ChatFinishReason finishReason, long? reasoningTokens = null) =>
        new(text, null, null, FinishReason: finishReason, ReasoningTokens: reasoningTokens);

    /// <summary>A reply that reports <paramref name="inputTokens"/> and <paramref name="outputTokens"/> in <c>ChatResponse.Usage</c>.</summary>
    public static ScriptedAnswer Reply(string text, double cost, long inputTokens, long outputTokens) =>
        new(text, cost, null, inputTokens, outputTokens);

    public static ScriptedAnswer Throw(Exception exception) => new(null, null, exception);
}

/// <summary>
/// A scripted <see cref="IChatClient"/> for extraction tests: each script is keyed by a marker string; a call
/// whose user message contains the marker gets the script's next answer (the last one repeats). A call no script
/// matches goes to the request-aware responder (<see cref="Respond"/>) when one is set: it builds the answer from the
/// user message itself. The cost is reported through <see cref="LlmUsage.CostKey"/>, like the OpenRouter client.
/// Records every call.
/// </summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly ConcurrentQueue<FakeChatCall> _calls = new();
    private readonly Dictionary<string, Queue<ScriptedAnswer>> _scripts = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private Func<string, ScriptedAnswer?>? _responder;

    /// <summary>
    /// Answers calls that no marker script matches with <paramref name="responder"/>, given the user message text; a null
    /// answer counts as no match.
    /// </summary>
    public ScriptedChatClient Respond(Func<string, ScriptedAnswer?> responder)
    {
        lock (_gate)
        {
            _responder = responder;
        }

        return this;
    }

    public IReadOnlyList<FakeChatCall> Calls => _calls.ToArray();

    /// <summary>Scripts the answers to calls whose user message contains <paramref name="marker"/>.</summary>
    public ScriptedChatClient On(string marker, params ScriptedAnswer[] answers)
    {
        lock (_gate)
        {
            _scripts[marker] = new Queue<ScriptedAnswer>(answers);
        }

        return this;
    }

    /// <summary>The calls whose user message contains <paramref name="marker"/>.</summary>
    public IReadOnlyList<FakeChatCall> CallsFor(string marker) =>
        Calls.Where(c => c.Messages.Any(m => m.Role == ChatRole.User && m.Text.Contains(marker, StringComparison.Ordinal))).ToList();

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var received = messages.ToList();
        _calls.Enqueue(new FakeChatCall(received, options, options.CarriesProfileData()));
        var user = string.Join('\n', received.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
        ScriptedAnswer answer;
        lock (_gate)
        {
            var script = _scripts.FirstOrDefault(s => user.Contains(s.Key, StringComparison.Ordinal)).Value;
            answer = script is not null
                ? script.Count > 1 ? script.Dequeue() : script.Peek()
                : _responder?.Invoke(user) ?? throw new InvalidOperationException("No script matches the call.");
        }

        if (answer.Exception is { } exception)
        {
            throw exception;
        }

        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, answer.Text));
        if (answer.Cost is { } cost)
        {
            response.AdditionalProperties = new AdditionalPropertiesDictionary { [LlmUsage.CostKey] = cost };
        }

        if (answer.InputTokens is not null || answer.OutputTokens is not null)
        {
            response.Usage = new UsageDetails { InputTokenCount = answer.InputTokens, OutputTokenCount = answer.OutputTokens };
        }

        response.FinishReason = answer.FinishReason;
        if (answer.ReasoningTokens is { } reasoning)
        {
            response.AdditionalProperties ??= [];
            response.AdditionalProperties[LlmUsage.ReasoningTokensKey] = reasoning;
        }

        return Task.FromResult(response);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The scripted chat client does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Holds every call that enters it until the test releases it, one at a time, and counts the calls in flight and the
/// highest number in flight at once. One gate can be shared by several fakes (a judge and a chat client) to count all
/// their calls together.
/// </summary>
public sealed class CallGate
{
    private readonly Lock _gate = new();
    private readonly Queue<TaskCompletionSource> _waiting = new();
    private int _inFlight;
    private int _peak;
    private int _entered;

    /// <summary>The calls in flight now (entered and not yet returned).</summary>
    public int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _inFlight;
            }
        }
    }

    /// <summary>The highest number of calls in flight at the same time so far.</summary>
    public int Peak
    {
        get
        {
            lock (_gate)
            {
                return _peak;
            }
        }
    }

    /// <summary>Every call that entered the gate.</summary>
    public int Entered
    {
        get
        {
            lock (_gate)
            {
                return _entered;
            }
        }
    }

    /// <summary>Runs <paramref name="call"/> once the test has released this call; counts it in flight until it returns.</summary>
    public async Task<T> PassAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _inFlight++;
            _entered++;
            _peak = Math.Max(_peak, _inFlight);
            _waiting.Enqueue(released);
        }

        try
        {
            await released.Task.WaitAsync(cancellationToken);
            return await call();
        }
        finally
        {
            lock (_gate)
            {
                _inFlight--;
            }
        }
    }

    /// <summary>Releases the longest-waiting call; false when no call is waiting.</summary>
    public bool ReleaseOne()
    {
        TaskCompletionSource next;
        lock (_gate)
        {
            if (!_waiting.TryDequeue(out next!))
            {
                return false;
            }
        }

        next.TrySetResult();
        return true;
    }

    /// <summary>Waits until <paramref name="count"/> calls are in flight together; fails after <paramref name="timeout"/>.</summary>
    public async Task WaitForInFlightAsync(int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (InFlight < count)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Only {InFlight} of {count} calls were in flight.");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>Releases waiting calls one at a time until <paramref name="run"/> ends; fails after <paramref name="timeout"/>.</summary>
    public async Task ReleaseOneByOneUntilAsync(Task run, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(run);
        var deadline = DateTime.UtcNow + timeout;
        while (!run.IsCompleted)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The run did not end.");
            }

            if (!ReleaseOne())
            {
                await Task.Delay(5);
            }
            else
            {
                await Task.Delay(1);
            }
        }
    }
}

/// <summary>An <see cref="IChatClient"/> that passes every call through a <see cref="CallGate"/> to an inner client.</summary>
public sealed class GatedChatClient(IChatClient inner, CallGate gate) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        gate.PassAsync(() => inner.GetResponseAsync(messages, options, cancellationToken), cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The gated chat client does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// A scripted <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> for deduplication tests: an input that
/// contains a scripted marker gets that marker's vector; any other input gets a one-hot vector of its own (the
/// same input always the same one), so unscripted inputs are mutually orthogonal. Can throw on its Nth call
/// (counted from 1), run test code before a call (<see cref="BeforeCall"/>, <see cref="BeforeEveryCall"/>) and
/// report a cost per call through <see cref="LlmUsage.CostKey"/>, like the OpenRouter generator. Records every
/// call's inputs; never touches the network.
/// </summary>
public sealed class ScriptedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int DefaultDimensions = 64;

    private readonly int _dimensions;
    private readonly ConcurrentQueue<FakeLlmCall> _calls = new();
    private readonly Dictionary<string, float[]> _scripts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _defaults = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private int _callCount;
    private int _throwOnCall;
    private Exception? _exception;
    private double? _costPerCall;
    private readonly Dictionary<int, Func<int, Task>> _beforeCall = [];
    private Func<int, Task>? _beforeEveryCall;

    /// <summary>A generator whose unscripted one-hot vectors have <paramref name="dimensions" /> components.</summary>
    public ScriptedEmbeddingGenerator(int dimensions = DefaultDimensions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);
        _dimensions = dimensions;
    }

    public IReadOnlyList<FakeLlmCall> Calls => _calls.ToArray();

    /// <summary>Every input of every call, in call order.</summary>
    public IReadOnlyList<string> Inputs => Calls.SelectMany(c => c.Inputs).ToList();

    /// <summary>Scripts the vector of inputs that contain <paramref name="marker"/>.</summary>
    public ScriptedEmbeddingGenerator On(string marker, params float[] vector)
    {
        lock (_gate)
        {
            _scripts[marker] = vector;
        }

        return this;
    }

    /// <summary>Throws <paramref name="exception"/> on the <paramref name="callNumber"/>th call (from 1); the call is still recorded.</summary>
    public ScriptedEmbeddingGenerator ThrowOnCall(int callNumber, Exception exception)
    {
        lock (_gate)
        {
            _throwOnCall = callNumber;
            _exception = exception;
        }

        return this;
    }

    /// <summary>Reports <paramref name="cost"/> (USD) under <see cref="LlmUsage.CostKey"/> on every successful call.</summary>
    public ScriptedEmbeddingGenerator WithCostPerCall(double cost)
    {
        lock (_gate)
        {
            _costPerCall = cost;
        }

        return this;
    }

    /// <summary>
    /// Runs <paramref name="hook"/> (given the call number) once, inside the <paramref name="callNumber"/>th call
    /// (from 1), after the call is recorded and before its vectors are produced.
    /// </summary>
    public ScriptedEmbeddingGenerator BeforeCall(int callNumber, Func<int, Task> hook)
    {
        lock (_gate)
        {
            _beforeCall[callNumber] = hook;
        }

        return this;
    }

    /// <summary>Runs <paramref name="hook"/> (given the call number) inside every call, before its vectors are produced.</summary>
    public ScriptedEmbeddingGenerator BeforeEveryCall(Func<int, Task> hook)
    {
        lock (_gate)
        {
            _beforeEveryCall = hook;
        }

        return this;
    }

    /// <summary>The inputs that contain <paramref name="marker"/>.</summary>
    public IReadOnlyList<string> InputsFor(string marker) =>
        Inputs.Where(i => i.Contains(marker, StringComparison.Ordinal)).ToList();

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        _calls.Enqueue(new FakeLlmCall(inputs, options, options.CarriesProfileData()));
        int callNumber;
        Func<int, Task>? hook;
        lock (_gate)
        {
            callNumber = ++_callCount;
            hook = _beforeCall.Remove(callNumber, out var once) ? once : _beforeEveryCall;
        }

        if (hook is not null)
        {
            await hook(callNumber);
        }

        var vectors = new List<Embedding<float>>(inputs.Count);
        double? cost;
        lock (_gate)
        {
            cost = _costPerCall;
            if (callNumber == _throwOnCall && _exception is { } exception)
            {
                throw exception;
            }

            foreach (var input in inputs)
            {
                vectors.Add(new Embedding<float>(VectorFor(input)));
            }
        }

        var result = new GeneratedEmbeddings<Embedding<float>>(vectors);
        if (cost is { } reported)
        {
            result.AdditionalProperties = new AdditionalPropertiesDictionary { [LlmUsage.CostKey] = reported };
        }

        return result;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private float[] VectorFor(string input)
    {
        var scripted = _scripts.FirstOrDefault(s => input.Contains(s.Key, StringComparison.Ordinal)).Value;
        if (scripted is not null)
        {
            return (float[])scripted.Clone();
        }

        if (!_defaults.TryGetValue(input, out var index))
        {
            index = _defaults.Count;
            if (index >= _dimensions)
            {
                throw new InvalidOperationException("Too many unscripted inputs for orthogonal default vectors.");
            }

            _defaults[input] = index;
        }

        var vector = new float[_dimensions];
        vector[index] = 1f;
        return vector;
    }
}

/// <summary>
/// Wraps a chat client and, on the first call only, awaits <paramref name="beforeFirstAnswer"/> (for example, a
/// committed write the test makes mid-run) before the inner client answers. Later calls go straight through.
/// </summary>
public sealed class FirstCallHookChatClient(IChatClient inner, Func<Task> beforeFirstAnswer) : IChatClient
{
    private int _calls;

    /// <summary>How many calls arrived.</summary>
    public int Calls => Volatile.Read(ref _calls);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _calls) == 1)
        {
            await beforeFirstAnswer();
        }

        return await inner.GetResponseAsync(messages, options, cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The first-call hook client does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() => inner.Dispose();
}
