using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ranking;

/// <summary>Settings under <c>Ranking</c>.</summary>
public sealed class RankingOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Ranking";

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

/// <summary>Rejects invalid ranking settings at startup, naming the setting.</summary>
public sealed class RankingOptionsValidator : IValidateOptions<RankingOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RankingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.MaxAttempts is >= RankingOptions.MinMaxAttempts and <= RankingOptions.MaxMaxAttempts
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{RankingOptions.SectionName}:{nameof(RankingOptions.MaxAttempts)} must be from {RankingOptions.MinMaxAttempts} to {RankingOptions.MaxMaxAttempts}.");
    }
}
