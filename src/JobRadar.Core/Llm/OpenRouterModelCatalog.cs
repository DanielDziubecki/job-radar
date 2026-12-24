using System.Text.Json;

namespace JobRadar.Core.Llm;

/// <summary>
/// Whether a model supports OpenRouter's <c>reasoning</c> parameter, read from the public models list
/// (GET <c>{Llm:BaseUrl}/models</c>, no API key) through the named "OpenRouter" <see cref="HttpClient"/>, so the
/// lookup is traced and logged like every OpenRouter call and never its body. A successful read is kept for the
/// life of the process; a failure (timeout, transport error, non-2xx, a body that can't be read) counts as
/// "not confirmed" and is remembered for <see cref="FailureRetryAfter"/>. Never throws except for the caller's
/// own cancellation.
/// </summary>
internal sealed class OpenRouterModelCatalog : IDisposable
{
    /// <summary>How long a failed read is remembered before the list is tried again.</summary>
    public static readonly TimeSpan FailureRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>The default time one read of the list may take.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly LlmOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HashSet<string>? _reasoningModels;
    private DateTimeOffset? _failedAt;

    public OpenRouterModelCatalog(LlmOptions options, IHttpClientFactory httpClientFactory, TimeProvider time, TimeSpan? timeout = null)
    {
        _options = options;
        _httpClientFactory = httpClientFactory;
        _time = time;
        _timeout = timeout ?? DefaultTimeout;
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>True only when the models list was read and lists "reasoning" for <paramref name="model"/> (ordinal id match).</summary>
    public async Task<bool> SupportsReasoningAsync(string model, CancellationToken cancellationToken)
    {
        var models = await ReasoningModelsAsync(cancellationToken).ConfigureAwait(false);
        return models is not null && models.Contains(model.Trim());
    }

    private async Task<HashSet<string>?> ReasoningModelsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _reasoningModels) is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_reasoningModels is { } read)
            {
                return read;
            }

            if (_failedAt is { } failed && _time.GetUtcNow() - failed < FailureRetryAfter)
            {
                return null;
            }

            var models = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (models is null)
            {
                _failedAt = _time.GetUtcNow();
            }
            else
            {
                Volatile.Write(ref _reasoningModels, models);
            }

            return models;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HashSet<string>?> ReadAsync(CancellationToken cancellationToken)
    {
        if (_options.ValidateBaseUrl(out var baseUri) is not null || baseUri is null)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            var client = _httpClientFactory.CreateClient(OpenRouterConnection.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{baseUri}/models"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
            return Parse(document.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static HashSet<string>? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } modelId
                && entry.TryGetProperty("supported_parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Array
                && parameters.EnumerateArray().Any(p => p.ValueKind == JsonValueKind.String && p.GetString() == "reasoning"))
            {
                models.Add(modelId);
            }
        }

        return models;
    }
}
