using Microsoft.Extensions.Options;

namespace JobRadar.Core.Extraction;

/// <summary>Settings under <c>Extraction</c>.</summary>
public sealed class ExtractionOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Extraction";

    /// <summary>The fewest allowed <see cref="MaxAttempts"/>.</summary>
    public const int MinMaxAttempts = 1;

    /// <summary>The most allowed <see cref="MaxAttempts"/>.</summary>
    public const int MaxMaxAttempts = 5;

    /// <summary>
    /// The total number of model calls per offer when the answer is not valid JSON or fails validation, from
    /// <see cref="MinMaxAttempts"/> to <see cref="MaxMaxAttempts"/>. Defaults to 2.
    /// </summary>
    public int MaxAttempts { get; set; } = 2;
}

/// <summary>Rejects invalid extraction settings at startup, naming the setting.</summary>
public sealed class ExtractionOptionsValidator : IValidateOptions<ExtractionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ExtractionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.MaxAttempts is >= ExtractionOptions.MinMaxAttempts and <= ExtractionOptions.MaxMaxAttempts
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.MaxAttempts)} must be from {ExtractionOptions.MinMaxAttempts} to {ExtractionOptions.MaxMaxAttempts}.");
    }
}
