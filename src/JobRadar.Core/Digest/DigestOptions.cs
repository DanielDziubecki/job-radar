using System.Text;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>Settings under <c>Digest</c>.</summary>
public sealed class DigestOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Digest";

    /// <summary>The fewest allowed <see cref="MaxOffers"/>.</summary>
    public const int MinMaxOffers = 3;

    /// <summary>The most allowed <see cref="MaxOffers"/>.</summary>
    public const int MaxMaxOffers = 10;

    /// <summary>The shortest allowed non-blank <see cref="LinkSigningKey"/>, in UTF-8 bytes.</summary>
    public const int MinSigningKeyBytes = 32;

    /// <summary>The full name of the <see cref="MaxOffers"/> setting.</summary>
    public const string MaxOffersSetting = SectionName + ":" + nameof(MaxOffers);

    /// <summary>The full name of the <see cref="LinkSigningKey"/> setting.</summary>
    public const string LinkSigningKeySetting = SectionName + ":" + nameof(LinkSigningKey);

    /// <summary>The full name of the <see cref="FeedbackBaseUrl"/> setting.</summary>
    public const string FeedbackBaseUrlSetting = SectionName + ":" + nameof(FeedbackBaseUrl);

    /// <summary>The most offers a digest lists, from <see cref="MinMaxOffers"/> to <see cref="MaxMaxOffers"/>. Defaults to 10.</summary>
    public int MaxOffers { get; set; } = 10;

    /// <summary>
    /// The secret that signs the 👍/👎 link tokens (HMAC-SHA256), at least <see cref="MinSigningKeyBytes"/> UTF-8
    /// bytes (<c>Digest__LinkSigningKey</c>). Optional: with it or <see cref="FeedbackBaseUrl"/> blank, composing still
    /// succeeds and the bodies have no feedback links.
    /// </summary>
    public string? LinkSigningKey { get; set; }

    /// <summary>
    /// The absolute http(s) URL, without query or fragment, that each feedback link points at with
    /// <c>?token=</c> appended. Optional: with it or <see cref="LinkSigningKey"/> blank, composing still succeeds and the
    /// bodies have no feedback links.
    /// </summary>
    public string? FeedbackBaseUrl { get; set; }

    /// <summary>
    /// True when <paramref name="value"/> is an absolute http or https URL with no query, no fragment and no
    /// surrounding whitespace (the token query is appended to the string as configured).
    /// </summary>
    public static bool IsValidFeedbackBaseUrl(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && string.Equals(value, value.Trim(), StringComparison.Ordinal)
        && !value.Contains('?', StringComparison.Ordinal)
        && !value.Contains('#', StringComparison.Ordinal)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

/// <summary>Rejects invalid digest settings at startup, naming the setting and never echoing the key.</summary>
public sealed class DigestOptionsValidator : IValidateOptions<DigestOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, DigestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.MaxOffers is < DigestOptions.MinMaxOffers or > DigestOptions.MaxMaxOffers)
        {
            failures.Add($"{DigestOptions.MaxOffersSetting} must be from {DigestOptions.MinMaxOffers} to {DigestOptions.MaxMaxOffers}.");
        }

        if (!string.IsNullOrWhiteSpace(options.LinkSigningKey)
            && Encoding.UTF8.GetByteCount(options.LinkSigningKey) < DigestOptions.MinSigningKeyBytes)
        {
            failures.Add($"{DigestOptions.LinkSigningKeySetting} must be blank or at least {DigestOptions.MinSigningKeyBytes} UTF-8 bytes.");
        }

        if (!string.IsNullOrWhiteSpace(options.FeedbackBaseUrl) && !DigestOptions.IsValidFeedbackBaseUrl(options.FeedbackBaseUrl))
        {
            failures.Add($"{DigestOptions.FeedbackBaseUrlSetting} must be blank or an absolute http(s) URL without a query, a fragment or surrounding whitespace.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// A digest operation needs a setting that is blank (file delivery's directory, the feedback endpoint's key). The
/// message names the setting, never a value.
/// </summary>
public sealed class DigestNotConfiguredException : InvalidOperationException
{
    /// <summary>Creates the exception for the blank <paramref name="setting"/>.</summary>
    public DigestNotConfiguredException(string setting)
        : base($"The digest is not configured: {setting} is not set.")
    {
        Setting = setting;
    }

    /// <summary>Creates the exception with a generic message.</summary>
    public DigestNotConfiguredException()
        : this("a Digest setting")
    {
    }

    /// <summary>Creates the exception with a message and an inner exception.</summary>
    public DigestNotConfiguredException(string message, Exception innerException)
        : base(message, innerException)
    {
        Setting = string.Empty;
    }

    /// <summary>The missing setting, e.g. <c>Digest:LinkSigningKey</c>.</summary>
    public string Setting { get; } = string.Empty;
}
