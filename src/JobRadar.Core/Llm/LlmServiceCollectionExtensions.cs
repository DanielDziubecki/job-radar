using JobRadar.Core.Criteria;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Llm;

/// <summary>Registers LLM access through OpenRouter (D6).</summary>
public static partial class LlmServiceCollectionExtensions
{
    /// <summary>The name of the <see cref="HttpClient"/> every OpenRouter call uses.</summary>
    public const string HttpClientName = OpenRouterConnection.HttpClientName;

    /// <summary>
    /// Adds one keyed <see cref="IChatClient"/> per step (<see cref="LlmSteps"/>) and one
    /// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/>, all on the named "OpenRouter" <see cref="HttpClient"/>
    /// (never follows redirects) against <c>Llm:BaseUrl</c>. Settings are read from <paramref name="configuration"/>
    /// when the container is built, so later layers still count. Nothing fails at startup for a missing key or
    /// model: a call throws <see cref="LlmNotConfiguredException"/> instead, and a startup log reports the status.
    /// </summary>
    public static IServiceCollection AddJobRadarLlm(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton(_ => LlmOptions.FromConfiguration(configuration));
        services.TryAddSingleton<ILlmApiKeyProvider, EnvironmentLlmApiKeyProvider>();
        services.AddHttpClient(HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers()
            .AddLogger(provider => new OpenRouterHttpLogger(provider.GetRequiredService<ILogger<OpenRouterHttpLogger>>()));
        services.AddSingleton(provider => new OpenRouterConnection(
            provider.GetRequiredService<LlmOptions>(),
            provider.GetRequiredService<ILlmApiKeyProvider>(),
            provider.GetRequiredService<IHttpClientFactory>()));
        services.TryAddSingleton(provider => new OpenRouterModelCatalog(
            provider.GetRequiredService<LlmOptions>(),
            provider.GetRequiredService<IHttpClientFactory>(),
            TimeProvider.System));
        foreach (var step in new[]
        {
            LlmSteps.Extraction, LlmSteps.Ranking, LlmSteps.Screening, LlmSteps.Tailoring,
            LlmSteps.MarketClassify, LlmSteps.MarketFilters, LlmSteps.MarketRerank, LlmSteps.MarketAnswer,
            LlmSteps.ApplicationHelper, LlmSteps.GroundingJudge, LlmSteps.SourceFilter, LlmSteps.BoardSetup,
        })
        {
            services.AddKeyedSingleton<IChatClient>(step, (provider, _) =>
                new OpenRouterChatClient(
                    provider.GetRequiredService<OpenRouterConnection>(), provider.GetRequiredService<OpenRouterModelCatalog>(), step));
        }

        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider =>
            new OpenRouterEmbeddingGenerator(provider.GetRequiredService<OpenRouterConnection>()));
        services.AddSingleton<ICriteriaJudge>(provider => new OpenRouterDecisionsJudge(
            provider.GetRequiredService<LlmOptions>(),
            provider.GetRequiredService<ILlmApiKeyProvider>(),
            provider.GetRequiredService<IHttpClientFactory>()));
        services.AddHostedService(provider => new LlmStatusLogger(
            provider.GetRequiredService<LlmOptions>(),
            ConfiguredKeyOutsideEnvironment(configuration),
            provider.GetRequiredService<ILogger<LlmOptions>>()));
        return services;
    }

    /// <summary>
    /// Adds the Langfuse prompt provider (D4): <see cref="PromptOptions"/> bound from the <c>Prompts</c> section,
    /// the named "Langfuse" <see cref="HttpClient"/> (never follows redirects, no HTTP loggers, like "OpenRouter")
    /// and <see cref="IPromptProvider"/>. The keys come from <c>Telemetry:Langfuse</c>; nothing fails at startup for
    /// missing keys or an invalid URL: a fetch falls back to the embedded prompt copy instead.
    /// </summary>
    public static IServiceCollection AddJobRadarPrompts(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<PromptOptions>().Bind(configuration.GetSection(PromptOptions.SectionName));
        services.TryAddSingleton(_ => TelemetryOptions.FromConfiguration(configuration));
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(LangfusePromptProvider.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.TryAddSingleton<IPromptProvider, LangfusePromptProvider>();
        return services;
    }

    /// <summary>Whether a source other than environment variables sets a non-blank <c>Llm:ApiKey</c>.</summary>
    private static bool ConfiguredKeyOutsideEnvironment(IConfiguration configuration)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return false;
        }

        return root.Providers
            .Where(p => p is not EnvironmentVariablesConfigurationProvider)
            .Any(p => p.TryGet(LlmOptions.ApiKeySetting, out var value) && !string.IsNullOrWhiteSpace(value));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "LLM embedding model is pinned to {EmbeddingModel}")]
    private static partial void LogEmbeddingModelPinned(ILogger logger, string embeddingModel);

    [LoggerMessage(Level = LogLevel.Information, Message = "LLM embedding model is not configured")]
    private static partial void LogEmbeddingModelNotConfigured(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The configured Llm:ApiKey is ignored: the key is read only from the environment variable Llm__ApiKey")]
    private static partial void LogConfiguredKeyIgnored(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LLM calls are disabled: {Setting} is invalid ({Reason})")]
    private static partial void LogInvalidBaseUrl(ILogger logger, string setting, string reason);

    /// <summary>Logs the LLM status at startup; never a key or a raw setting value other than the embedding model.</summary>
    private sealed class LlmStatusLogger(LlmOptions options, bool configuredKeyIgnored, ILogger logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (options.ValidateBaseUrl(out _) is { } reason)
            {
                LogInvalidBaseUrl(logger, LlmOptions.BaseUrlSetting, reason);
            }

            if (configuredKeyIgnored)
            {
                LogConfiguredKeyIgnored(logger);
            }

            if (options.EmbeddingModel is { } model)
            {
                LogEmbeddingModelPinned(logger, model);
            }
            else
            {
                LogEmbeddingModelNotConfigured(logger);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
