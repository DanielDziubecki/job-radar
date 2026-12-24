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

    /// <summary>The fewest allowed <see cref="MaxParallel"/>.</summary>
    public const int MinMaxParallel = 1;

    /// <summary>The most allowed <see cref="MaxParallel"/>.</summary>
    public const int MaxMaxParallel = 20;

    /// <summary>
    /// The total number of model calls per offer when the answer is not valid JSON or fails validation, from
    /// <see cref="MinMaxAttempts"/> to <see cref="MaxMaxAttempts"/>. Defaults to 2.
    /// </summary>
    public int MaxAttempts { get; set; } = 2;

    /// <summary>
    /// The most offers one run checks and extracts at the same time, from <see cref="MinMaxParallel"/> to
    /// <see cref="MaxMaxParallel"/>; 1 handles one offer at a time. Defaults to 5.
    /// </summary>
    public int MaxParallel { get; set; } = 5;
}

/// <summary>Rejects invalid extraction settings at startup, naming each wrong setting.</summary>
public sealed class ExtractionOptionsValidator : IValidateOptions<ExtractionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ExtractionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.MaxAttempts is not (>= ExtractionOptions.MinMaxAttempts and <= ExtractionOptions.MaxMaxAttempts))
        {
            failures.Add(
                $"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.MaxAttempts)} must be from {ExtractionOptions.MinMaxAttempts} to {ExtractionOptions.MaxMaxAttempts}.");
        }

        if (options.MaxParallel is not (>= ExtractionOptions.MinMaxParallel and <= ExtractionOptions.MaxMaxParallel))
        {
            failures.Add(
                $"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.MaxParallel)} must be from {ExtractionOptions.MinMaxParallel} to {ExtractionOptions.MaxMaxParallel}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
