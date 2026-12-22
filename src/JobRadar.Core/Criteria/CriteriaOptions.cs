using Microsoft.Extensions.Options;

namespace JobRadar.Core.Criteria;

/// <summary>Settings under <c>Criteria</c>.</summary>
public sealed class CriteriaOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Criteria";

    /// <summary>The full name of <see cref="DropProbability"/>.</summary>
    public const string DropProbabilitySetting = SectionName + ":" + nameof(DropProbability);

    /// <summary>
    /// The lowest 'fails' probability at which a criterion drops an offer before extraction (see
    /// <see cref="CriteriaDropRule"/>), greater than 0 and at most 1. Defaults to 0.9.
    /// </summary>
    public double DropProbability { get; set; } = 0.9;
}

/// <summary>Rejects invalid criteria settings at startup, naming the setting.</summary>
public sealed class CriteriaOptionsValidator : IValidateOptions<CriteriaOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, CriteriaOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.DropProbability is > 0 and <= 1
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{CriteriaOptions.DropProbabilitySetting} must be greater than 0 and at most 1.");
    }
}
