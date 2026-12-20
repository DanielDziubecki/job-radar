using Microsoft.Extensions.Configuration;

namespace JobRadar.Core.Llm;

/// <summary>
/// Settings under <c>Prompts</c>: <c>Prompts:BaseUrl</c> (the Langfuse prompt API base, HTTPS only),
/// <c>Prompts:CacheTtl</c>, <c>Prompts:Timeout</c>, and per-name pins <c>Prompts:Versions:{name}</c> (a positive
/// integer) and <c>Prompts:Labels:{name}</c>. A version wins over a label; with neither, Langfuse serves its
/// <c>production</c> label.
/// </summary>
public sealed class PromptOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Prompts";

    /// <summary>The Langfuse Cloud prompt API base (D7), used when <c>Prompts:BaseUrl</c> is blank.</summary>
    public const string DefaultBaseUrl = "https://cloud.langfuse.com";

    /// <summary>The setting name of the base URL.</summary>
    public const string BaseUrlSetting = "Prompts:BaseUrl";

    /// <summary>The base URL of the Langfuse prompt API.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>How long a successful Langfuse answer is cached; a fallback is never cached.</summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The timeout of one prompt request.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Pinned versions per prompt name, as raw setting values; a positive integer adds <c>?version=N</c>.</summary>
    public Dictionary<string, string> Versions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Labels per prompt name; a label adds <c>?label=X</c> when no version is pinned.</summary>
    public Dictionary<string, string> Labels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Binds the <c>Prompts</c> section of <paramref name="configuration"/>.</summary>
    public static PromptOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new PromptOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>
    /// Validates <see cref="BaseUrl"/> (blank means <see cref="DefaultBaseUrl"/>): an absolute HTTPS URL with no
    /// userinfo, query or fragment; loopback HTTP is not allowed. Returns null and the cleaned URL (no trailing
    /// slash), or a reason that never contains the raw value.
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

    /// <summary>The setting name of a prompt's pinned version.</summary>
    public static string VersionSetting(string name) => $"Prompts:Versions:{name}";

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
