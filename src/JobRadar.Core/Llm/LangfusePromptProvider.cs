using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Llm;

/// <summary>
/// Fetches a named text prompt from Langfuse (<c>GET /api/public/v2/prompts/{name}</c>, with a pinned version or
/// label when configured) through the named "Langfuse" <see cref="HttpClient"/> (never follows redirects), caches
/// successful answers for <see cref="PromptOptions.CacheTtl"/> measured with the injected <see cref="TimeProvider"/>,
/// and falls back to the embedded repo copy when the keys are missing, the base URL is invalid, or the call fails
/// (transport error, timeout, non-2xx, or a body that is not a text prompt). The Basic auth value is built from the
/// key pair alone (<see cref="LangfuseCredentials"/>), so an invalid telemetry endpoint never disables prompts.
/// Logs and exceptions carry the prompt name and a reason code or status only, never prompt text or a response body.
/// </summary>
public sealed partial class LangfusePromptProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<PromptOptions> options,
    TelemetryOptions telemetry,
    TimeProvider timeProvider,
    ILogger<LangfusePromptProvider> logger) : IPromptProvider
{
    /// <summary>The name of the <see cref="HttpClient"/> every Langfuse prompt call uses.</summary>
    public const string HttpClientName = "Langfuse";

    private readonly Dictionary<string, (PromptResolution Resolution, DateTimeOffset FetchedAt)> _cache = [];
    private readonly Lock _gate = new();

    /// <inheritdoc />
    public async Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        lock (_gate)
        {
            if (_cache.TryGetValue(name, out var cached) && timeProvider.GetUtcNow() - cached.FetchedAt < settings.CacheTtl)
            {
                return cached.Resolution;
            }
        }

        var embedded = PromptResolution.Embedded(name, EmbeddedPrompts.Text(name));
        var publicKey = telemetry.Langfuse.PublicKey;
        var secretKey = telemetry.Langfuse.SecretKey;
        if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            // Debug, not Warning: a worker without keys is the normal offline case, and every run would warn.
            LogKeysMissing(logger, name);
            return embedded;
        }

        var reason = settings.ValidateBaseUrl(out var baseUri);
        if (reason is not null || baseUri is null)
        {
            LogInvalidBaseUrl(logger, name, PromptOptions.BaseUrlSetting, reason ?? "malformed");
            return embedded;
        }

        string query;
        if (settings.Versions.TryGetValue(name, out var rawVersion))
        {
            if (!int.TryParse(rawVersion?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) || version < 1)
            {
                LogInvalidVersion(logger, name, PromptOptions.VersionSetting(name));
                return embedded;
            }

            query = $"?version={version.ToString(CultureInfo.InvariantCulture)}";
        }
        else if (settings.Labels.TryGetValue(name, out var label) && !string.IsNullOrWhiteSpace(label))
        {
            query = $"?label={Uri.EscapeDataString(label.Trim())}";
        }
        else
        {
            query = string.Empty;
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = settings.Timeout;
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{baseUri.AbsoluteUri.TrimEnd('/')}/api/public/v2/prompts/{Uri.EscapeDataString(name)}{query}"));
            request.Headers.TryAddWithoutValidation("Authorization", LangfuseCredentials.BasicAuthorization(publicKey, secretKey));
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogFetchFailedStatus(logger, name, (int)response.StatusCode);
                return embedded;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (ParseTextPrompt(body) is not { } fetched)
            {
                LogInvalidBody(logger, name);
                return embedded;
            }

            var resolution = new PromptResolution(name, fetched.Text, fetched.Version.ToString(CultureInfo.InvariantCulture), PromptResolution.LangfuseSource);
            lock (_gate)
            {
                _cache[name] = (resolution, timeProvider.GetUtcNow());
            }

            return resolution;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A timeout arrives as a cancellation the caller did not request; it is a failure like any other.
            LogFetchFailed(logger, name, exception.GetType().Name);
            return embedded;
        }
    }

    /// <summary>The text and version of a Langfuse text-prompt body, or null when it is not one.</summary>
    private static (string Text, int Version)? ParseTextPrompt(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() != "text"
                || !root.TryGetProperty("prompt", out var prompt)
                || prompt.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(prompt.GetString())
                || !root.TryGetProperty("version", out var versionElement)
                || !versionElement.TryGetInt32(out var version)
                || version < 1)
            {
                return null;
            }

            return (prompt.GetString()!, version);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Prompt {PromptName} uses the embedded copy: the Langfuse keys are not configured (keys_missing)")]
    private static partial void LogKeysMissing(ILogger logger, string promptName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prompt {PromptName} uses the embedded copy: {Setting} is invalid ({Reason})")]
    private static partial void LogInvalidBaseUrl(ILogger logger, string promptName, string setting, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prompt {PromptName} uses the embedded copy: {Setting} is not a positive integer (invalid_version)")]
    private static partial void LogInvalidVersion(ILogger logger, string promptName, string setting);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prompt {PromptName} uses the embedded copy: Langfuse answered HTTP {Status}")]
    private static partial void LogFetchFailedStatus(ILogger logger, string promptName, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prompt {PromptName} uses the embedded copy (invalid_body)")]
    private static partial void LogInvalidBody(ILogger logger, string promptName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prompt {PromptName} uses the embedded copy ({Reason})")]
    private static partial void LogFetchFailed(ILogger logger, string promptName, string reason);
}
