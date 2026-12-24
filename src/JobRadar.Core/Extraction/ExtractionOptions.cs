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

    /// <summary>The fewest allowed <see cref="MaxEmptyAnswerRetries"/>; 0 turns the retries off.</summary>
    public const int MinMaxEmptyAnswerRetries = 0;

    /// <summary>The most allowed <see cref="MaxEmptyAnswerRetries"/>.</summary>
    public const int MaxMaxEmptyAnswerRetries = 5;

    /// <summary>The fewest allowed <see cref="MaxParallel"/>.</summary>
    public const int MinMaxParallel = 1;

    /// <summary>The most allowed <see cref="MaxParallel"/>.</summary>
    public const int MaxMaxParallel = 20;

    /// <summary>The fewest allowed <see cref="StopAfterConsecutiveFailures"/>.</summary>
    public const int MinStopAfterConsecutiveFailures = 1;

    /// <summary>The most allowed <see cref="StopAfterConsecutiveFailures"/>.</summary>
    public const int MaxStopAfterConsecutiveFailures = 1000;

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

    /// <summary>
    /// How many times an offer stored Failed with <c>answer_empty</c> or <c>answer_truncated</c> is extracted again for the
    /// same content, from <see cref="MinMaxEmptyAnswerRetries"/> to <see cref="MaxMaxEmptyAnswerRetries"/>. Defaults to 1.
    /// </summary>
    public int MaxEmptyAnswerRetries { get; set; } = 1;

    /// <summary>
    /// How many offers in a row may end Failed with the same failure code before the run stops and leaves the rest due,
    /// from <see cref="MinStopAfterConsecutiveFailures"/> to <see cref="MaxStopAfterConsecutiveFailures"/>. Defaults to 10.
    /// </summary>
    public int StopAfterConsecutiveFailures { get; set; } = 10;

    /// <summary>The default <see cref="MaxUsdPerRun"/>, set by the owner (2026-12-24).</summary>
    public const decimal DefaultMaxUsdPerRun = 2.00m;

    /// <summary>
    /// The most USD one run may spend on its criteria-judge and extraction calls together, above 0. Before each call the
    /// run reserves that call's upper bound and starts no call that doesn't fit. Defaults to <see cref="DefaultMaxUsdPerRun"/>.
    /// </summary>
    public decimal MaxUsdPerRun { get; set; } = DefaultMaxUsdPerRun;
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

        if (options.MaxEmptyAnswerRetries is not (>= ExtractionOptions.MinMaxEmptyAnswerRetries and <= ExtractionOptions.MaxMaxEmptyAnswerRetries))
        {
            failures.Add(
                $"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.MaxEmptyAnswerRetries)} must be from {ExtractionOptions.MinMaxEmptyAnswerRetries} to {ExtractionOptions.MaxMaxEmptyAnswerRetries}.");
        }

        if (options.StopAfterConsecutiveFailures is not (>= ExtractionOptions.MinStopAfterConsecutiveFailures and <= ExtractionOptions.MaxStopAfterConsecutiveFailures))
        {
            failures.Add(
                $"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.StopAfterConsecutiveFailures)} must be from {ExtractionOptions.MinStopAfterConsecutiveFailures} to {ExtractionOptions.MaxStopAfterConsecutiveFailures}.");
        }

        if (options.MaxUsdPerRun <= 0m)
        {
            failures.Add($"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.MaxUsdPerRun)} must be a decimal above 0 (USD).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
