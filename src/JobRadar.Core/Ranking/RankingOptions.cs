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

    /// <summary>
    /// The most UTF-8 bytes of the owner's CV a CV-backed ranking request carries (the cap is applied in bytes, the
    /// cost projection's <c>utf8-bytes</c> token bound); at least 1. Defaults to 4000.
    /// </summary>
    public int MaxCvTokens { get; set; } = 4000;

    /// <summary>
    /// How many due offers the vector prefilter keeps for scoring when more than this many are due
    /// (<c>Ranking:PrefilterTopN</c>); 0 (the default) turns the prefilter off. At least 0.
    /// </summary>
    public int PrefilterTopN { get; set; }

    /// <summary>The optional cheap-model screening before strong ranking (<c>Ranking:Cascade</c>).</summary>
    public RankingCascadeOptions Cascade { get; set; } = new();
}

/// <summary>Settings under <c>Ranking:Cascade</c>: the cheap-model screening step before strong ranking.</summary>
public sealed class RankingCascadeOptions
{
    /// <summary>
    /// Whether every offer that passes the hard filter is screened by the cheap model keyed
    /// <see cref="Llm.LlmSteps.Screening"/> before strong ranking. Defaults to false: nothing changes while it is off.
    /// </summary>
    public bool Enabled { get; set; }
}

/// <summary>Rejects invalid ranking settings at startup, naming the setting.</summary>
public sealed class RankingOptionsValidator : IValidateOptions<RankingOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RankingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.MaxAttempts is < RankingOptions.MinMaxAttempts or > RankingOptions.MaxMaxAttempts)
        {
            failures.Add($"{RankingOptions.SectionName}:{nameof(RankingOptions.MaxAttempts)} must be from {RankingOptions.MinMaxAttempts} to {RankingOptions.MaxMaxAttempts}.");
        }

        if (options.MaxCvTokens < 1)
        {
            failures.Add($"{RankingOptions.SectionName}:{nameof(RankingOptions.MaxCvTokens)} must be at least 1.");
        }

        if (options.PrefilterTopN < 0)
        {
            failures.Add($"{RankingOptions.SectionName}:{nameof(RankingOptions.PrefilterTopN)} must be at least 0.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
