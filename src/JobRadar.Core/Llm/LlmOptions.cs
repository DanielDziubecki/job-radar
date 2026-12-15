using Microsoft.Extensions.Configuration;

namespace JobRadar.Core.Llm;

/// <summary>
/// Settings under <c>Llm</c>: <c>Llm:BaseUrl</c>, <c>Llm:Steps:{Extraction,Ranking}:Model</c> and
/// <c>Llm:Embeddings:Model</c>. The API key is not a setting here: it comes only from
/// <see cref="ILlmApiKeyProvider"/>. Model settings may be blank; a step fails only when it is used.
/// </summary>
public sealed class LlmOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Llm";

    /// <summary>The OpenRouter OpenAI-compatible endpoint, used when <c>Llm:BaseUrl</c> is blank.</summary>
    public const string DefaultBaseUrl = "https://openrouter.ai/api/v1";

    /// <summary>The setting name of the base URL.</summary>
    public const string BaseUrlSetting = "Llm:BaseUrl";

    /// <summary>The setting name a key in configuration would have; it is ignored (the key is read from the environment only).</summary>
    public const string ApiKeySetting = "Llm:ApiKey";

    /// <summary>The setting name of the pinned embedding model.</summary>
    public const string EmbeddingModelSetting = "Llm:Embeddings:Model";

    /// <summary>The base URL of the OpenAI-compatible API.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The model (or preset) per step.</summary>
    public LlmStepsOptions Steps { get; set; } = new();

    /// <summary>The pinned embedding model.</summary>
    public LlmModelOptions Embeddings { get; set; } = new();

    /// <summary>Binds the <c>Llm</c> section of <paramref name="configuration"/>.</summary>
    public static LlmOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new LlmOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>The setting name of a step's model.</summary>
    public static string StepModelSetting(string step) => $"Llm:Steps:{StepSection(step)}:Model";

    /// <summary>The configured model of <paramref name="step"/>, or null when blank.</summary>
    public string? StepModel(string step)
    {
        var model = StepSection(step) switch
        {
            "Extraction" => Steps.Extraction.Model,
            "Ranking" => Steps.Ranking.Model,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(model) ? null : model.Trim();
    }

    /// <summary>The configured embedding model, or null when blank.</summary>
    public string? EmbeddingModel =>
        string.IsNullOrWhiteSpace(Embeddings.Model) ? null : Embeddings.Model.Trim();

    /// <summary>
    /// Validates <see cref="BaseUrl"/> (blank means <see cref="DefaultBaseUrl"/>): an absolute HTTPS URL with no
    /// userinfo, query or fragment. Returns null and the cleaned URL (no trailing slash), or a reason that
    /// never contains the raw value.
    /// </summary>
    public string? ValidateBaseUrl(out Uri? baseUri)
    {
        baseUri = null;
        var trimmed = string.IsNullOrWhiteSpace(BaseUrl) ? DefaultBaseUrl : BaseUrl.Trim();
        // On Unix "/path" parses as an absolute file URI; it is still not an endpoint.
        if (trimmed.StartsWith('/') || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return "malformed: not an absolute URI";
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return "HTTPS required";
        }

        // Uri drops an empty userinfo ("https://@host"), so the raw authority is checked too.
        if (uri.UserInfo.Length > 0 || RawAuthority(trimmed).Contains('@', StringComparison.Ordinal))
        {
            return "credentials not allowed in the URL";
        }

        if (uri.Query.Length > 0 || trimmed.Contains('?', StringComparison.Ordinal))
        {
            return "query string not allowed in the URL";
        }

        if (uri.Fragment.Length > 0 || trimmed.Contains('#', StringComparison.Ordinal))
        {
            return "fragment not allowed in the URL";
        }

        baseUri = new Uri($"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}");
        return null;
    }

    private static string StepSection(string step) => step switch
    {
        LlmSteps.Extraction => "Extraction",
        LlmSteps.Ranking => "Ranking",
        _ => throw new ArgumentOutOfRangeException(nameof(step), step, "Unknown LLM step."),
    };

    private static string RawAuthority(string absoluteUri)
    {
        var start = absoluteUri.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += 3;
        var end = absoluteUri.IndexOfAny(['/', '?', '#'], start);
        return end < 0 ? absoluteUri[start..] : absoluteUri[start..end];
    }
}

/// <summary>Settings under <c>Llm:Steps</c>.</summary>
public sealed class LlmStepsOptions
{
    /// <summary>The extraction step.</summary>
    public LlmModelOptions Extraction { get; set; } = new();

    /// <summary>The ranking step.</summary>
    public LlmModelOptions Ranking { get; set; } = new();
}

/// <summary>One model setting.</summary>
public sealed class LlmModelOptions
{
    /// <summary>The OpenRouter model slug or preset, passed through as is.</summary>
    public string? Model { get; set; }
}

/// <summary>The step names; each keys one <c>IChatClient</c> registration.</summary>
public static class LlmSteps
{
    /// <summary>Structured extraction of offers.</summary>
    public const string Extraction = "extraction";

    /// <summary>LLM scoring of offers.</summary>
    public const string Ranking = "ranking";
}

/// <summary>Thrown when an LLM step runs but a setting it needs (key, base URL or model) is missing or invalid.</summary>
public sealed class LlmNotConfiguredException : InvalidOperationException
{
    /// <summary>Creates the exception for <paramref name="setting"/>.</summary>
    public LlmNotConfiguredException(string setting, string problem)
        : base($"LLM access is not configured: {setting} {problem}.")
    {
        Setting = setting;
    }

    /// <summary>The setting that is missing or invalid.</summary>
    public string Setting { get; }
}

/// <summary>
/// Thrown when OpenRouter answers with an error or the call fails on the way. Carries the HTTP status but
/// never the response body, which may echo the request.
/// </summary>
public sealed class LlmRequestFailedException : Exception
{
    /// <summary>Creates the exception for an HTTP status or, when it is null, for a failure of type <paramref name="failure"/>.</summary>
    public LlmRequestFailedException(int? status, string failure)
        : base(status is { } code
            ? $"The OpenRouter request failed with HTTP status {code}."
            : $"The OpenRouter request failed ({failure}).")
    {
        Status = status;
    }

    /// <summary>The HTTP status, when there was a response.</summary>
    public int? Status { get; }
}

/// <summary>Supplies the OpenRouter API key. A host or a test can register its own.</summary>
public interface ILlmApiKeyProvider
{
    /// <summary>The key, or null when none is set.</summary>
    string? GetApiKey();
}

/// <summary>The default: the process environment variable <c>Llm__ApiKey</c>, never a configuration file or argument.</summary>
public sealed class EnvironmentLlmApiKeyProvider : ILlmApiKeyProvider
{
    /// <summary>The environment variable that holds the key.</summary>
    public const string VariableName = "Llm__ApiKey";

    /// <inheritdoc />
    public string? GetApiKey()
    {
        var value = Environment.GetEnvironmentVariable(VariableName);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
