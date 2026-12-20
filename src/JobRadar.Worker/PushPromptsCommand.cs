using System.Text;
using System.Text.Json;
using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker;

/// <summary>
/// The <c>push-prompts</c> command: uploads the embedded repo copies of the three step prompts to Langfuse prompt
/// management (<c>POST /api/public/v2/prompts</c>, type text, no labels). Exits 0 when all three were created,
/// 2 when the Langfuse keys are missing (nothing sent), and 1 for an invalid <c>Prompts:BaseUrl</c> or any
/// non-2xx or transport failure. Logs the prompt name and the returned version only, never prompt text.
/// </summary>
internal static partial class PushPromptsCommand
{
    public const string Name = "push-prompts";

    public const int Pushed = 0;

    public const int Failed = 1;

    public const int NotConfigured = 2;

    private const string LoggerCategory = "JobRadar.Worker." + nameof(PushPromptsCommand);

    public static async Task<int> RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        try
        {
            var telemetry = services.GetRequiredService<TelemetryOptions>();
            var options = services.GetRequiredService<IOptions<PromptOptions>>().Value;
            var publicKey = telemetry.Langfuse.PublicKey;
            var secretKey = telemetry.Langfuse.SecretKey;
            if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(secretKey))
            {
                LogNoKeys(logger);
                return NotConfigured;
            }

            var reason = options.ValidateBaseUrl(out var baseUri);
            if (reason is not null || baseUri is null)
            {
                LogInvalidBaseUrl(logger, PromptOptions.BaseUrlSetting, reason ?? "malformed");
                return Failed;
            }

            var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(LangfusePromptProvider.HttpClientName);
            client.Timeout = options.Timeout;
            var url = new Uri($"{baseUri.AbsoluteUri.TrimEnd('/')}/api/public/v2/prompts");
            foreach (var name in EmbeddedPrompts.Names)
            {
                var body = JsonSerializer.Serialize(new { name, type = "text", prompt = EmbeddedPrompts.Text(name) });
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.TryAddWithoutValidation("Authorization", LangfuseCredentials.BasicAuthorization(publicKey, secretKey));
                using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    LogPushFailedStatus(logger, name, (int)response.StatusCode);
                    return Failed;
                }

                var version = await ReturnedVersionAsync(response, cancellationToken).ConfigureAwait(false);
                LogPushed(logger, name, version);
            }

            return Pushed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, exception.GetType().Name);
            return Failed;
        }
    }

    /// <summary>The version Langfuse reports for the created prompt, or 0 when the body carries none.</summary>
    private static async Task<int> ReturnedVersionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("version", out var version)
                && version.TryGetInt32(out var value)
                ? value
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "push-prompts: the Langfuse keys are not configured (Telemetry:Langfuse:PublicKey and Telemetry:Langfuse:SecretKey); nothing was sent")]
    private static partial void LogNoKeys(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "push-prompts: {Setting} is invalid ({Reason}); nothing was sent")]
    private static partial void LogInvalidBaseUrl(ILogger logger, string setting, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Prompt {PromptName} pushed to Langfuse (version {Version})")]
    private static partial void LogPushed(ILogger logger, string promptName, int version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prompt {PromptName} push failed: Langfuse answered HTTP {Status}")]
    private static partial void LogPushFailedStatus(ILogger logger, string promptName, int status);

    [LoggerMessage(Level = LogLevel.Error, Message = "push-prompts failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
