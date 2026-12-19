using JobRadar.Core.Cost;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Worker.Tests.Cost;

/// <summary>The worst-case monthly projection of the deployed settings (M1-T11 AC8 to AC11), without a database.</summary>
public sealed class CostProjectionTests
{
    private const string ExtractModel = "vendor-a/extract-1";
    private const string RankModel = "vendor-b/rank-2";
    private const string EmbedModel = "vendor-c/embed-3";

    /// <summary>
    /// Settings whose projection is worked out by hand in <see cref="TheBaselineProjectionMatchesTheHandComputedBreakdown"/>.
    /// Prices are $ per million tokens; all three models are distinct, every limit and volume set.
    /// </summary>
    private static Dictionary<string, string?> Baseline() => new()
    {
        ["Llm:Steps:Extraction:Model"] = ExtractModel,
        ["Llm:Steps:Ranking:Model"] = RankModel,
        ["Llm:Embeddings:Model"] = EmbedModel,
        ["Llm:Limits:Extraction:MaxInputTokens"] = "10000",
        ["Llm:Limits:Extraction:MaxOutputTokens"] = "1000",
        ["Llm:Limits:Ranking:MaxInputTokens"] = "20000",
        ["Llm:Limits:Ranking:MaxOutputTokens"] = "500",
        ["Llm:Limits:Embeddings:MaxInputTokens"] = "2000",
        ["Llm:Limits:Embeddings:MaxBatchSize"] = "10",
        ["Extraction:MaxAttempts"] = "2",
        ["Ranking:MaxAttempts"] = "3",
        ["CostProjection:Volumes:ExtractedOffersPerDay"] = "20",
        ["CostProjection:Volumes:RankedOffersPerDay"] = "10",
        ["CostProjection:Volumes:EmbeddedInputsPerDay"] = "45",
        ["CostProjection:Volumes:CvReplacementsPerMonth"] = "2",
        ["CostProjection:Volumes:OffersRescoredPerCvReplacement"] = "5",
        ["CostProjection:Prices:0:Model"] = ExtractModel,
        ["CostProjection:Prices:0:InputUsdPerMillionTokens"] = "0.1",
        ["CostProjection:Prices:0:OutputUsdPerMillionTokens"] = "0.4",
        ["CostProjection:Prices:0:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:0:RequestUsd"] = "0",
        ["CostProjection:Prices:0:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:0:Coverage"] = "all-charges",
        ["CostProjection:Prices:1:Model"] = RankModel,
        ["CostProjection:Prices:1:InputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:1:OutputUsdPerMillionTokens"] = "4",
        ["CostProjection:Prices:1:RequestOverheadTokens"] = "200",
        ["CostProjection:Prices:1:RequestUsd"] = "0.0001",
        ["CostProjection:Prices:1:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:1:Coverage"] = "all-charges",
        ["CostProjection:Prices:2:Model"] = EmbedModel,
        ["CostProjection:Prices:2:InputUsdPerMillionTokens"] = "0.02",
        ["CostProjection:Prices:2:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:2:RequestUsd"] = "0.001",
        ["CostProjection:Prices:2:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:2:Coverage"] = "all-charges",
    };

    private static CostProjectionResult Evaluate(Dictionary<string, string?> settings) =>
        CostProjection.Evaluate(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    private static Dictionary<string, string?> With(params (string Key, string? Value)[] changes)
    {
        var settings = Baseline();
        foreach (var (key, value) in changes)
        {
            if (value is null)
            {
                settings.Remove(key);
            }
            else
            {
                settings[key] = value;
            }
        }

        return settings;
    }

    private static CostStepProjection Step(CostProjectionResult result, string step) => Assert.Single(result.Steps, s => s.Step == step);

    // ---- AC7, AC8: exact request counts and USD -------------------------------------------------------------------

    [Fact]
    public void TheBaselineProjectionMatchesTheHandComputedBreakdown()
    {
        var result = Evaluate(Baseline());

        Assert.True(result.Approved);
        // Extraction: 20/day × 31 × 2 attempts = 1240 requests;
        //   each (10000 + 100) × 0.1/1e6 + 1000 × 0.4/1e6 + 0 = 0.00101 + 0.0004 = 0.00141 → 1.7484.
        Assert.Equal(new CostStepProjection("extraction", 1240, 1.7484m), Step(result, "extraction"));
        // Ranking: 10/day × 31 × 3 = 930; each (20000 + 200) × 1/1e6 + 500 × 4/1e6 + 0.0001 = 0.0202 + 0.002 + 0.0001 = 0.0223 → 20.739.
        Assert.Equal(new CostStepProjection("ranking", 930, 20.739m), Step(result, "ranking"));
        // Rescoring: 2 × 5 × 3 = 30 requests at 0.0223 = 0.669.
        Assert.Equal(new CostStepProjection("rescoring", 30, 0.669m), Step(result, "rescoring"));
        // Embeddings: ceil(45/10) = 5 requests per snapshot attempt; (45 × 2000 + 5 × 100) × 0.02/1e6 + 5 × 0.001
        //   = 0.00181 + 0.005 = 0.00681 per attempt; × 3 attempts × 31 days = 93 attempts → 465 requests, 0.63333.
        Assert.Equal(new CostStepProjection("embeddings", 465, 0.63333m), Step(result, "embeddings"));
        Assert.Equal(23.78973m, result.MonthlyUsd);
        Assert.False(result.Warning);
        Assert.Matches("^[0-9a-f]{64}$", result.AssumptionsHash);
    }

    [Fact]
    public void TheEmbeddingStepCountsEverySplitRequestWithOverheadNotOneUnsplitRequestOfNewOffersInOneAttempt()
    {
        var result = Evaluate(Baseline());

        var embeddings = Step(result, "embeddings");
        // Undercounts a correct projection must exceed (each worked out from the same baseline prices):
        var unsplitOneRequest = ((45m * 2000 + 100) * 0.02m / 1_000_000m + 0.001m) * 93;         // 0.25077
        var newOffersOnly = ((20m * 2000 + 2 * 100) * 0.02m / 1_000_000m + 2 * 0.001m) * 93;     // 0.260772
        var oneAttempt = ((45m * 2000 + 5 * 100) * 0.02m / 1_000_000m + 5 * 0.001m) * 31;        // 0.21111
        Assert.Equal(5 * 93, embeddings.Requests);
        Assert.True(embeddings.Usd > unsplitOneRequest);
        Assert.True(embeddings.Usd > newOffersOnly);
        Assert.True(embeddings.Usd > oneAttempt);
    }

    [Fact]
    public void SettingsWithinBudgetWithoutSplitOverheadAreOverBudgetWithIt()
    {
        // Embedding RequestUsd 0.04: split, (45 × 2000 + 5 × 100) × 0.02/1e6 + 5 × 0.04 = 0.20181 per attempt → 18.76833,
        // total 41.92473. Priced as one unsplit request, 0.041802 per attempt → 3.887586, total 27.044016.
        var settings = With(("CostProjection:Prices:2:RequestUsd", "0.04"));
        var withoutSplitOverhead = 23.78973m - 0.63333m + ((45m * 2000 + 100) * 0.02m / 1_000_000m + 0.04m) * 93;

        var result = Evaluate(settings);

        Assert.True(withoutSplitOverhead <= 30m);
        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.True(result.MonthlyUsd > 30m);
        Assert.Null(result.AssumptionsHash);
    }

    [Fact]
    public void TheHighestValueOfEachFieldAcrossDuplicateEntriesForOneModelIsUsed()
    {
        var settings = With(
            ("CostProjection:Prices:3:Model", RankModel),
            ("CostProjection:Prices:3:InputUsdPerMillionTokens", "0.5"),
            ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "8"),
            ("CostProjection:Prices:3:RequestOverheadTokens", "100"),
            ("CostProjection:Prices:3:RequestUsd", "0"),
            ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
            ("CostProjection:Prices:3:Coverage", "all-charges"));

        var result = Evaluate(settings);

        // Input 1 (entry 1), output 8 (entry 3), overhead 200 (entry 1), RequestUsd 0.0001 (entry 1):
        // (20200 × 1 + 500 × 8)/1e6 + 0.0001 = 0.0243 per request → 930 × 0.0243 = 22.599.
        Assert.Equal(22.599m, Step(result, "ranking").Usd);
    }

    // ---- AC9: rejections -------------------------------------------------------------------------------------------

    public static TheoryData<string, string?, string> Rejections() => new()
    {
        { "Llm:Steps:Ranking:Model", "@preset/ranking", CostRejection.UnpinnedModel },
        { "Llm:Steps:Ranking:Model", "openrouter/auto", CostRejection.UnpinnedModel },
        { "Llm:Steps:Extraction:Model", "Vendor/Model", CostRejection.UnpinnedModel },
        { "Llm:Embeddings:Model", null, CostRejection.UnpinnedModel },
        { "Llm:Steps:Ranking:Model", "vendor-b/rank-2:online", CostRejection.UnsupportedRoute },
        { "Llm:Steps:Extraction:Model", "vendor-x/unpriced", CostRejection.MissingPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:OutputUsdPerMillionTokens", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "1,5", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-1", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "NaN", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestOverheadTokens", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestOverheadTokens", "-5", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestUsd", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestUsd", "abc", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:TokenBound", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:TokenBound", "tokenizer", CostRejection.UnsupportedTokenBound },
        { "CostProjection:Prices:2:Coverage", null, CostRejection.UncoveredCharge },
        { "CostProjection:Prices:1:Coverage", "tokens-only", CostRejection.UncoveredCharge },
        { "Llm:Limits:Extraction:MaxInputTokens", null, CostRejection.InvalidLimit },
        { "Llm:Limits:Ranking:MaxOutputTokens", "0", CostRejection.InvalidLimit },
        { "Llm:Limits:Embeddings:MaxBatchSize", "ten", CostRejection.InvalidLimit },
        { "Llm:Limits:Embeddings:MaxInputTokens", "99999999999", CostRejection.InvalidLimit },
        { "CostProjection:Volumes:ExtractedOffersPerDay", null, CostRejection.InvalidVolume },
        { "CostProjection:Volumes:RankedOffersPerDay", "0", CostRejection.InvalidVolume },
        { "CostProjection:Volumes:EmbeddedInputsPerDay", "many", CostRejection.InvalidVolume },
        { "CostProjection:Volumes:CvReplacementsPerMonth", "-1", CostRejection.InvalidVolume },
        { "CostProjection:Volumes:OffersRescoredPerCvReplacement", null, CostRejection.InvalidVolume },
        { "Extraction:MaxAttempts", "0", CostRejection.InvalidRetries },
        { "Ranking:MaxAttempts", "6", CostRejection.InvalidRetries },
        { "Ranking:MaxAttempts", "two", CostRejection.InvalidRetries },
        { "Llm:BaseUrl", "https://llm.example.test/v1", CostRejection.UnsupportedEndpoint },
        { "Llm:BaseUrl", "http://openrouter.ai/api/v1", CostRejection.UnsupportedEndpoint },
        { "CostProjection:Volumes:RankedOffersPerDay", "20", CostRejection.OverBudget },
    };

    [Theory]
    [MemberData(nameof(Rejections))]
    public void EachInvalidOrUnpricedSettingGivesItsReasonAndNoApproval(string key, string? value, string reason)
    {
        var result = Evaluate(With((key, value)));

        Assert.Equal(reason, result.Reason);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
        if (value is not null && reason != CostRejection.OverBudget)
        {
            Assert.DoesNotContain(value, result.Setting ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("CostProjection:Prices:0:InputUsdPerMillionTokens")]
    [InlineData("CostProjection:Prices:0:OutputUsdPerMillionTokens")]
    [InlineData("CostProjection:Prices:0:RequestOverheadTokens")]
    [InlineData("CostProjection:Prices:1:RequestUsd")]
    public void AnExplicitZeroRateOverheadOrRequestUsdIsAccepted(string key)
    {
        var result = Evaluate(With((key, "0")));

        Assert.True(result.Approved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("https://openrouter.ai/api/v1/")]
    public void TheOpenRouterDefaultEndpointUnsetOrExplicitIsAccepted(string? baseUrl)
    {
        Assert.True(Evaluate(With(("Llm:BaseUrl", baseUrl))).Approved);
    }

    [Fact]
    public void MaxAttemptsUnsetIsTwoForBothSteps()
    {
        var result = Evaluate(With(("Extraction:MaxAttempts", null), ("Ranking:MaxAttempts", null)));

        Assert.Equal(20 * 31 * 2, Step(result, "extraction").Requests);
        Assert.Equal(10 * 31 * 2, Step(result, "ranking").Requests);
    }

    // ---- AC10: warning boundaries -----------------------------------------------------------------------------------

    /// <summary>
    /// Settings whose only cost is RequestUsd 0.01 on each ranking request: 31 ranking requests (1 a day, 1 attempt) plus
    /// one CV replacement rescoring <paramref name="rescored"/> offers, so the monthly total is 0.31 + 0.01 × rescored.
    /// </summary>
    private static Dictionary<string, string?> RankingRequestsOnly(int rescored) => With(
        ("Ranking:MaxAttempts", "1"),
        ("CostProjection:Volumes:RankedOffersPerDay", "1"),
        ("CostProjection:Volumes:CvReplacementsPerMonth", "1"),
        ("CostProjection:Volumes:OffersRescoredPerCvReplacement", rescored.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ("CostProjection:Prices:0:InputUsdPerMillionTokens", "0"),
        ("CostProjection:Prices:0:OutputUsdPerMillionTokens", "0"),
        ("CostProjection:Prices:1:InputUsdPerMillionTokens", "0"),
        ("CostProjection:Prices:1:OutputUsdPerMillionTokens", "0"),
        ("CostProjection:Prices:1:RequestUsd", "0.01"),
        ("CostProjection:Prices:2:InputUsdPerMillionTokens", "0"),
        ("CostProjection:Prices:2:RequestUsd", "0"));

    [Theory]
    [InlineData(2369, "24.00", true, false)]
    [InlineData(2370, "24.01", true, true)]
    [InlineData(2969, "30.00", true, true)]
    [InlineData(2970, "30.01", false, true)]
    public void TheWarningStartsAboveTwentyFourDollarsAndApprovalEndsAboveThirty(int rescored, string total, bool approved, bool warning)
    {
        var expected = decimal.Parse(total, System.Globalization.CultureInfo.InvariantCulture);

        var result = Evaluate(RankingRequestsOnly(rescored));

        Assert.Equal(expected, result.MonthlyUsd);
        Assert.Equal(approved, result.Approved);
        Assert.Equal(warning, result.Warning);
        if (!approved)
        {
            Assert.Equal(CostRejection.OverBudget, result.Reason);
        }
    }

    // ---- AC11: the hash covers every assumption ----------------------------------------------------------------------

    public static TheoryData<string, string?> HashInputs() => new()
    {
        { "Llm:Steps:Ranking:Model", ExtractModel },
        { "Llm:Embeddings:Model", ExtractModel },
        { "Llm:BaseUrl", "https://openrouter.ai/api/v1" },
        { "Llm:Limits:Extraction:MaxInputTokens", "9999" },
        { "Llm:Limits:Extraction:MaxOutputTokens", "999" },
        { "Llm:Limits:Ranking:MaxInputTokens", "19999" },
        { "Llm:Limits:Ranking:MaxOutputTokens", "499" },
        { "Llm:Limits:Embeddings:MaxInputTokens", "1999" },
        { "Llm:Limits:Embeddings:MaxBatchSize", "9" },
        { "Extraction:MaxAttempts", "1" },
        { "Ranking:MaxAttempts", "2" },
        { "CostProjection:Volumes:ExtractedOffersPerDay", "19" },
        { "CostProjection:Volumes:RankedOffersPerDay", "9" },
        { "CostProjection:Volumes:EmbeddedInputsPerDay", "44" },
        { "CostProjection:Volumes:CvReplacementsPerMonth", "1" },
        { "CostProjection:Volumes:OffersRescoredPerCvReplacement", "4" },
        { "CostProjection:Prices:0:InputUsdPerMillionTokens", "0.11" },
        { "CostProjection:Prices:1:OutputUsdPerMillionTokens", "4.5" },
        { "CostProjection:Prices:2:RequestOverheadTokens", "101" },
        { "CostProjection:Prices:2:RequestUsd", "0.0011" },
    };

    [Theory]
    [MemberData(nameof(HashInputs))]
    public void ChangingAnyAssumptionChangesTheHash(string key, string? value)
    {
        var baseline = Evaluate(Baseline()).AssumptionsHash;

        var changed = Evaluate(With((key, value)));

        Assert.True(changed.Approved, changed.Reason);
        if (key == "Llm:BaseUrl")
        {
            // The explicit default is the same endpoint as unset; a changed endpoint can't be approved (unsupported_endpoint).
            Assert.Equal(baseline, changed.AssumptionsHash);
        }
        else
        {
            Assert.NotEqual(baseline, changed.AssumptionsHash);
        }
    }

    [Fact]
    public void TheHashIsTheSameForTheSameSettingsAndIgnoresTrailingZeros()
    {
        var first = Evaluate(Baseline()).AssumptionsHash;
        var second = Evaluate(With(("CostProjection:Prices:1:InputUsdPerMillionTokens", "1.000"))).AssumptionsHash;

        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData("TokenBound")]
    [InlineData("Coverage")]
    public void TheTokenBoundAndCoverageDeclarationsAreRequiredBeforeAnyHashExists(string field)
    {
        // The only accepted values are fixed, so the hash records them; a missing or other value has no hash at all.
        var result = Evaluate(With(($"CostProjection:Prices:0:{field}", "other")));

        Assert.Null(result.AssumptionsHash);
    }
}
