using JobRadar.Core.Cost;
using JobRadar.Core.Llm;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Core.Extraction;

/// <summary>
/// The upper bound in USD of one criteria-judge call and one extraction attempt, which an extraction run reserves against
/// its spending limit before the call: the step's declared price at its full limits
/// (<see cref="CostProjection.RequestBoundUsd"/>). Read from configuration at each run, so a changed price applies at the
/// next run. Null when the step has no valid price entry or limit.
/// </summary>
public sealed class ExtractionCostBounds(IConfiguration configuration)
{
    /// <summary>The upper bound of one criteria-judge call, or null.</summary>
    public decimal? CriteriaJudgeUsd() => CostProjection.RequestBoundUsd(configuration, LlmSteps.CriteriaJudge);

    /// <summary>The upper bound of one extraction attempt, or null.</summary>
    public decimal? ExtractionUsd() => CostProjection.RequestBoundUsd(configuration, LlmSteps.Extraction);
}
