namespace JobRadar.Worker.MarketEval;

/// <summary>The <c>MarketEval</c> settings: where the question set lives, where the report goes and the pass bars.</summary>
public sealed class MarketEvalOptions
{
    public const string SectionName = "MarketEval";

    /// <summary>The question-set JSON file, in a checkout of the private job-radar-evals repo, never in this repo.</summary>
    public string? SetPath { get; set; }

    /// <summary>Where the JSON report is written; defaults to the working directory.</summary>
    public string ReportPath { get; set; } = "market-eval-report.json";

    public MarketEvalThresholds Thresholds { get; set; } = new();
}

/// <summary>The minimum overall score each metric must reach; a null metric (no applicable question) never fails.</summary>
public sealed class MarketEvalThresholds
{
    public double MinRecall { get; set; } = 0.8;

    public double MinPrecision { get; set; } = 0.8;

    public double MinNumericMatch { get; set; } = 1.0;

    public double MinNotEnoughDataAccuracy { get; set; } = 1.0;

    /// <summary>The plan's quality bar: every answer cites an offer or an SQL result.</summary>
    public double MinCitationShare { get; set; } = 1.0;
}
