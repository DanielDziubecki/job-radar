using System.Globalization;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Deduplication;

/// <summary>Settings under <c>Deduplication</c>.</summary>
public sealed class DeduplicationOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Deduplication";

    /// <summary>The setting name of <see cref="DeduplicationSimilarityOptions.Threshold"/>.</summary>
    public const string ThresholdSetting = "Deduplication:Similarity:Threshold";

    /// <summary>The setting name of <see cref="DeduplicationSimilarityOptions.WindowDays"/>.</summary>
    public const string WindowDaysSetting = "Deduplication:Similarity:WindowDays";

    /// <summary>Pass 2: embedding similarity.</summary>
    public DeduplicationSimilarityOptions Similarity { get; set; } = new();
}

/// <summary>Settings under <c>Deduplication:Similarity</c>.</summary>
public sealed class DeduplicationSimilarityOptions
{
    /// <summary>The default <see cref="Threshold"/>.</summary>
    public const double DefaultThreshold = 0.92;

    /// <summary>The default <see cref="WindowDays"/>.</summary>
    public const int DefaultWindowDays = 30;

    /// <summary>The fewest allowed <see cref="WindowDays"/>.</summary>
    public const int MinWindowDays = 1;

    /// <summary>The most allowed <see cref="WindowDays"/>.</summary>
    public const int MaxWindowDays = 365;

    /// <summary>
    /// Two representatives are linked when the cosine similarity of their embeddings is at least this value,
    /// in (0, 1]. Defaults to <see cref="DefaultThreshold"/>.
    /// </summary>
    public double Threshold { get; set; } = DefaultThreshold;

    /// <summary>
    /// Two representatives are compared only when their raw offers were fetched at most this many days apart,
    /// from <see cref="MinWindowDays"/> to <see cref="MaxWindowDays"/>. Defaults to <see cref="DefaultWindowDays"/>.
    /// </summary>
    public int WindowDays { get; set; } = DefaultWindowDays;

    /// <summary>
    /// Parses the raw setting values (invariant culture). A blank or absent value keeps the default; a value that
    /// does not parse becomes an invalid one (NaN or 0), so the validator rejects it and names the setting.
    /// </summary>
    internal void Apply(string? threshold, string? windowDays)
    {
        if (!string.IsNullOrWhiteSpace(threshold))
        {
            Threshold = double.TryParse(threshold, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN;
        }

        if (!string.IsNullOrWhiteSpace(windowDays))
        {
            WindowDays = int.TryParse(windowDays, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }
    }
}

/// <summary>Rejects invalid deduplication settings at startup, naming the setting.</summary>
public sealed class DeduplicationOptionsValidator : IValidateOptions<DeduplicationOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, DeduplicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.Similarity.Threshold is not (> 0 and <= 1))
        {
            failures.Add($"{DeduplicationOptions.ThresholdSetting} must be a number greater than 0 and at most 1.");
        }

        if (options.Similarity.WindowDays is not (>= DeduplicationSimilarityOptions.MinWindowDays and <= DeduplicationSimilarityOptions.MaxWindowDays))
        {
            failures.Add($"{DeduplicationOptions.WindowDaysSetting} must be a whole number from {DeduplicationSimilarityOptions.MinWindowDays} to {DeduplicationSimilarityOptions.MaxWindowDays}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
