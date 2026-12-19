using System.Net;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Auth;

/// <summary>Settings under <c>Auth</c>: the single owner and the Google OAuth client. All three are required.</summary>
public sealed class AuthOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Auth";

    /// <summary>The full name of the <see cref="OwnerEmail"/> setting.</summary>
    public const string OwnerEmailSetting = SectionName + ":" + nameof(OwnerEmail);

    /// <summary>The full name of the Google client id setting.</summary>
    public const string ClientIdSetting = SectionName + ":" + nameof(Google) + ":" + nameof(GoogleClientOptions.ClientId);

    /// <summary>The full name of the Google client secret setting.</summary>
    public const string ClientSecretSetting = SectionName + ":" + nameof(Google) + ":" + nameof(GoogleClientOptions.ClientSecret);

    /// <summary>The one Google account allowed in; compared trimmed and case-insensitively.</summary>
    public string? OwnerEmail { get; set; }

    /// <summary>The Google OAuth web client.</summary>
    public GoogleClientOptions Google { get; set; } = new();
}

/// <summary>Settings under <c>Auth:Google</c>.</summary>
public sealed class GoogleClientOptions
{
    /// <summary>The OAuth client id.</summary>
    public string? ClientId { get; set; }

    /// <summary>The OAuth client secret; set only in Railway.</summary>
    public string? ClientSecret { get; set; }
}

/// <summary>Rejects missing Auth settings at startup, naming the setting and never its value.</summary>
public sealed class AuthOptionsValidator : IValidateOptions<AuthOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.OwnerEmail))
        {
            failures.Add($"{AuthOptions.OwnerEmailSetting} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.Google.ClientId))
        {
            failures.Add($"{AuthOptions.ClientIdSetting} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.Google.ClientSecret))
        {
            failures.Add($"{AuthOptions.ClientSecretSetting} is required.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Settings under <c>ForwardedHeaders</c>: the proxy networks whose X-Forwarded-* headers are trusted.</summary>
public sealed class ForwardedHeadersSettings
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "ForwardedHeaders";

    /// <summary>The full name of the <see cref="KnownNetworks"/> setting.</summary>
    public const string KnownNetworksSetting = SectionName + ":" + nameof(KnownNetworks);

    /// <summary>A comma-separated list of CIDR networks; blank trusts only loopback.</summary>
    public string? KnownNetworks { get; set; }

    /// <summary>The parsed networks; null when any entry is not a valid CIDR.</summary>
    public static IReadOnlyList<IPNetwork>? Parse(string? value)
    {
        var networks = new List<IPNetwork>();
        foreach (var entry in (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPNetwork.TryParse(entry, out var network))
            {
                return null;
            }

            networks.Add(network);
        }

        return networks;
    }
}

/// <summary>Rejects an invalid <c>ForwardedHeaders:KnownNetworks</c> at startup, naming the setting and never its value.</summary>
public sealed class ForwardedHeadersSettingsValidator : IValidateOptions<ForwardedHeadersSettings>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ForwardedHeadersSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ForwardedHeadersSettings.Parse(options.KnownNetworks) is null
            ? ValidateOptionsResult.Fail($"{ForwardedHeadersSettings.KnownNetworksSetting} must be a comma-separated list of CIDR networks, e.g. 10.0.0.0/8.")
            : ValidateOptionsResult.Success;
    }
}
