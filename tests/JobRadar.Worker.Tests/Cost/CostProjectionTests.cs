using JobRadar.Core.Cost;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Worker.Tests.Cost;

/// <summary>The worst-case monthly projection of the deployed settings (M1-T11 AC8 to AC11), without a database.</summary>
public sealed class CostProjectionTests
{
    private const string ExtractModel = "vendor-a/extract-1";
    private const string RankModel = "vendor-b/rank-2";
    private const string EmbedModel = "vendor-c/embed-3";
    private const string ScreenModel = "vendor-d/screen-1";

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
        // No board setups, so the hand-computed totals below are the other steps' alone; the board-setup section sets it.
        ["CostProjection:Volumes:BoardSetupsPerMonth"] = "0",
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

    private static Dictionary<string, string?> Changed(Dictionary<string, string?> settings, string key, string value)
    {
        settings[key] = value;
        return settings;
    }

    private static CostStepProjection Step(CostProjectionResult result, string step) => Assert.Single(result.Steps, s => s.Step == step);

    private const string TailoringModelSetting = "Llm:Steps:Tailoring:Model";
    private const string TailoringInputSetting = "Llm:Limits:Tailoring:MaxInputTokens";
    private const string TailoringOutputSetting = "Llm:Limits:Tailoring:MaxOutputTokens";
    private const string TailoringVolumeSetting = "CostProjection:Volumes:TailoringAttemptsPerMonth";

    private static Dictionary<string, string?> WithTailoring() => With(
        (TailoringModelSetting, "vendor-e/tailor-1"),
        (TailoringInputSetting, "10000"),
        (TailoringOutputSetting, "500"),
        (TailoringVolumeSetting, "100"),
        ("CostProjection:Prices:3:Model", "vendor-e/tailor-1"),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", "2"),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "3"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "100"),
        ("CostProjection:Prices:3:RequestUsd", "0.01"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"));

    [Fact]
    public void TailoringPricesEveryAllowedAttemptAtFullLimitsAndTheHighestDeclaredCharges()
    {
        var settings = WithTailoring();
        settings["CostProjection:Prices:4:Model"] = "vendor-e/tailor-1";
        settings["CostProjection:Prices:4:InputUsdPerMillionTokens"] = "1";
        settings["CostProjection:Prices:4:OutputUsdPerMillionTokens"] = "4";
        settings["CostProjection:Prices:4:RequestOverheadTokens"] = "200";
        settings["CostProjection:Prices:4:RequestUsd"] = "0.001";
        settings["CostProjection:Prices:4:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:4:Coverage"] = "all-charges";

        var result = Evaluate(settings);

        Assert.True(result.Approved, result.Reason);
        // 100 × ((10000 + 200) × 2/1e6 + 500 × 4/1e6 + 0.01) = 3.24.
        Assert.Equal(new CostStepProjection("tailoring", 100, 3.24m), Step(result, "tailoring"));
        Assert.Equal(27.02973m, result.MonthlyUsd);
        Assert.True(result.Warning);
    }

    [Theory]
    [InlineData("3", null)]
    [InlineData("3.0000000000000000000000000001", CostRejection.OverBudget)]
    public void TheCombinedBudgetUsesTheExactTotalBeforeRounding(string outputRate, string? reason)
    {
        var settings = WithTailoring();
        settings[TailoringVolumeSetting] = "1";
        settings["CostProjection:Prices:3:RequestUsd"] = "6.18857";
        settings["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = outputRate;

        var result = Evaluate(settings);

        // The baseline is $23.78973; the one attempt is exactly $6.21027 at the lower rate.
        Assert.Equal(reason, result.Reason);
        Assert.True(result.Warning);
        if (reason is null)
        {
            Assert.Equal(30m, result.MonthlyUsd);
        }
        else
        {
            Assert.Null(result.AssumptionsHash);
        }
    }

    [Theory]
    [InlineData(TailoringModelSetting, null, CostRejection.UnpinnedModel)]
    [InlineData(TailoringModelSetting, " ", CostRejection.UnpinnedModel)]
    [InlineData(TailoringModelSetting, "@preset/tailor", CostRejection.UnpinnedModel)]
    [InlineData(TailoringModelSetting, "vendor-e/tailor-1:online", CostRejection.UnsupportedRoute)]
    [InlineData(TailoringModelSetting, "vendor-e/unpriced", CostRejection.MissingPrice)]
    [InlineData(TailoringInputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(TailoringInputSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(TailoringOutputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(TailoringOutputSetting, "many", CostRejection.InvalidLimit)]
    [InlineData(TailoringVolumeSetting, null, CostRejection.InvalidVolume)]
    [InlineData(TailoringVolumeSetting, "", CostRejection.InvalidVolume)]
    [InlineData(TailoringVolumeSetting, "0", CostRejection.InvalidVolume)]
    [InlineData(TailoringVolumeSetting, "10000001", CostRejection.InvalidVolume)]
    [InlineData("CostProjection:Prices:3:OutputUsdPerMillionTokens", null, CostRejection.InvalidPrice)]
    [InlineData("CostProjection:Prices:3:TokenBound", "tokenizer", CostRejection.UnsupportedTokenBound)]
    [InlineData("CostProjection:Prices:3:Coverage", "tokens-only", CostRejection.UncoveredCharge)]
    public void OptingIntoTailoringRequiresEveryValidAssumption(string key, string? value, string reason)
    {
        var settings = WithTailoring();
        settings[key] = value;

        var result = Evaluate(settings);

        Assert.Equal(reason, result.Reason);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("10000001")]
    public void AnExplicitInvalidAllowanceAloneOptsInAndIsRefused(string allowance)
    {
        var result = Evaluate(With((TailoringVolumeSetting, allowance)));

        Assert.Equal(CostRejection.InvalidVolume, result.Reason);
        Assert.Null(result.AssumptionsHash);
    }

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

    /// <summary>
    /// The baseline with the embedding input rate at 0.5 USD per million tokens and the given embedding overhead; the
    /// flat fees (RequestUsd 0.001 on each of the 5 split requests) and the request counts stay as they are.
    /// </summary>
    private static Dictionary<string, string?> EmbeddingOverhead(string overheadTokens) => With(
        ("CostProjection:Prices:2:InputUsdPerMillionTokens", "0.5"),
        ("CostProjection:Prices:2:RequestOverheadTokens", overheadTokens));

    [Fact]
    public void SettingsWithinBudgetWithoutPerRequestEmbeddingOverheadAreApproved()
    {
        // Chat steps 1.7484 + 20.739 + 0.669 = 23.1564. Embeddings: (45 × 2000 + 5 × 0) × 0.5/1e6 + 5 × 0.001 = 0.05
        // per attempt × 93 = 4.65. Total 27.8064.
        var result = Evaluate(EmbeddingOverhead("0"));

        Assert.True(result.Approved);
        Assert.Equal(27.8064m, result.MonthlyUsd);
    }

    [Fact]
    public void TheSameSettingsAreOverBudgetOnlyBecauseEverySplitRequestCarriesItsOverheadTokens()
    {
        // Overhead 20000 tokens on each of the 5 split requests: (90000 + 5 × 20000) × 0.5/1e6 + 0.005 = 0.1 per attempt
        // × 93 = 9.3, total 32.4564. With the overhead on one request only it would be (90000 + 20000) × 0.5/1e6 + 0.005
        // = 0.06 × 93 = 5.58, total 28.7364: within budget. Flat fees and request counts are the same in both.
        var result = Evaluate(EmbeddingOverhead("20000"));

        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.Equal(32.4564m, result.MonthlyUsd);
        Assert.Equal(new CostStepProjection("embeddings", 465, 9.3m), Step(result, "embeddings"));
        Assert.Null(result.AssumptionsHash);
    }

    [Fact]
    public void StepTotalsThatFitButWhoseSumOverflowsAreOverBudgetNotAFailure()
    {
        // Extraction 1240 requests × 5e25 = 6.2e28 and ranking 930 × 5e25 = 4.65e28 each fit in a decimal (max ≈ 7.9e28);
        // their sum does not.
        var result = Evaluate(With(
            ("CostProjection:Prices:0:RequestUsd", "5e25"),
            ("CostProjection:Prices:1:RequestUsd", "5e25"),
            ("CostProjection:Volumes:CvReplacementsPerMonth", "0")));

        Assert.Equal(CostRejection.OverBudget, result.Reason);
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
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "Infinity", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-Infinity", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-1e-29", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-0.0000000000000000000000000000001", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-0", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestUsd", "1e-40", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestUsd", "0.12345678901234567890123456789012", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:OutputUsdPerMillionTokens", "1e30", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestOverheadTokens", "-1e-29", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestOverheadTokens", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestOverheadTokens", "-5", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestUsd", null, CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:RequestUsd", "abc", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "0", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "0.0", CostRejection.InvalidPrice },
        { "CostProjection:Prices:0:OutputUsdPerMillionTokens", "0.00", CostRejection.InvalidPrice },
        { "CostProjection:Prices:1:OutputUsdPerMillionTokens", "0e5", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:InputUsdPerMillionTokens", "0", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:OutputUsdPerMillionTokens", "0", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:OutputUsdPerMillionTokens", "", CostRejection.InvalidPrice },
        { "CostProjection:Prices:2:OutputUsdPerMillionTokens", "  ", CostRejection.InvalidPrice },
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
        { "Ranking:MaxAttempts", string.Empty, CostRejection.InvalidRetries },
        { "Extraction:MaxAttempts", "  ", CostRejection.InvalidRetries },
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
        if (!string.IsNullOrWhiteSpace(value) && reason != CostRejection.OverBudget)
        {
            Assert.DoesNotContain(value, result.Setting ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("CostProjection:Prices:0:RequestOverheadTokens")]
    [InlineData("CostProjection:Prices:2:RequestOverheadTokens")]
    [InlineData("CostProjection:Prices:1:RequestUsd")]
    public void AnExplicitZeroOverheadOrRequestUsdIsAcceptedButNeverAZeroTokenRate(string key)
    {
        var result = Evaluate(With((key, "0")));

        Assert.True(result.Approved);
    }

    [Theory]
    [InlineData("0.0")]
    [InlineData("0e5")]
    [InlineData("0.000")]
    public void AnExplicitZeroWrittenAnotherWayIsStillAcceptedAsZero(string zero)
    {
        var result = Evaluate(With(("CostProjection:Prices:1:RequestUsd", zero)));

        Assert.True(result.Approved, result.Reason);
        // Ranking without its 0.0001 RequestUsd: each request 0.0222 → 930 × 0.0222 = 20.646.
        Assert.Equal(20.646m, Step(result, "ranking").Usd);
    }

    /// <summary>The baseline plus a fourth price entry for a model no step uses, complete and valid unless changed.</summary>
    private static Dictionary<string, string?> WithUnusedModelEntry(string? field = null, string? value = null)
    {
        var settings = With(
            ("CostProjection:Prices:3:Model", "vendor-z/unused-9"),
            ("CostProjection:Prices:3:InputUsdPerMillionTokens", "0.3"),
            ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "0.6"),
            ("CostProjection:Prices:3:RequestOverheadTokens", "10"),
            ("CostProjection:Prices:3:RequestUsd", "0"),
            ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
            ("CostProjection:Prices:3:Coverage", "all-charges"));
        if (field is not null)
        {
            var key = $"CostProjection:Prices:3:{field}";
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

    [Fact]
    public void AValidPriceEntryForAModelNoStepUsesChangesNothingAndNeedsNoOutputRate()
    {
        var withEntry = Evaluate(WithUnusedModelEntry());
        var withoutOutput = Evaluate(WithUnusedModelEntry("OutputUsdPerMillionTokens", null));

        Assert.True(withEntry.Approved, withEntry.Reason);
        Assert.Equal(23.78973m, withEntry.MonthlyUsd);
        Assert.True(withoutOutput.Approved, withoutOutput.Reason);
    }

    /// <summary>The baseline plus a fourth, higher-priced entry (900/900) whose Model is <paramref name="model"/>.</summary>
    private static Dictionary<string, string?> WithHigherPricedEntry(string model) => With(
        ("CostProjection:Prices:3:Model", model),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", "900"),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "900"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "200"),
        ("CostProjection:Prices:3:RequestUsd", "0.5"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"));

    public static TheoryData<string, bool> MalformedPriceModels()
    {
        var data = new TheoryData<string, bool>();
        foreach (var model in new[] { "Vendor-B/Rank-2", "vendor-b/rank-2:online", "@preset/ranking", "openrouter/auto", "vendor-b" })
        {
            data.Add(model, true);
            data.Add(model, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MalformedPriceModels))]
    public void APriceEntryWithAMalformedModelIsAnInvalidPriceNamingOnlyTheSetting(string model, bool higherPriced)
    {
        var settings = higherPriced ? WithHigherPricedEntry(model) : WithUnusedModelEntry("Model", model);

        var result = Evaluate(settings);

        Assert.Equal(CostRejection.InvalidPrice, result.Reason);
        Assert.Equal("CostProjection:Prices:3:Model", result.Setting);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
    }

    [Fact]
    public void APaddedWellFormedPriceModelIsAcceptedAndPricesItsModel()
    {
        var result = Evaluate(With(
            ("CostProjection:Prices:3:Model", " vendor-b/rank-2 "),
            ("CostProjection:Prices:3:InputUsdPerMillionTokens", "0.5"),
            ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "2"),
            ("CostProjection:Prices:3:RequestOverheadTokens", "50"),
            ("CostProjection:Prices:3:RequestUsd", "0"),
            ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
            ("CostProjection:Prices:3:Coverage", "all-charges")));

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(23.78973m, result.MonthlyUsd);
    }

    [Fact]
    public void AnExactlyRepresentableRateWithTwentyNineSignificantDigitsIsAcceptedUnrounded()
    {
        var result = Evaluate(With(("CostProjection:Prices:1:InputUsdPerMillionTokens", "1.0000000000000000000000000001")));

        Assert.True(result.Approved, result.Reason);
        Assert.True(result.MonthlyUsd > 23.78973m);
        Assert.True(Step(result, "ranking").Usd > 20.739m);
        Assert.NotEqual(Evaluate(Baseline()).AssumptionsHash, result.AssumptionsHash);
    }

    [Theory]
    [InlineData("79228162514264337593543950335")]
    [InlineData("7.9228162514264337593543950335e28")]
    [InlineData("+7.9228162514264337593543950335E+28")]
    [InlineData("79228162514264337593543950335.000")]
    [InlineData("1.00000000000000000000000000000000")]
    public void AValueADecimalHoldsExactlyIsAcceptedHoweverItIsWritten(string value)
    {
        var result = Evaluate(WithUnusedModelEntry("InputUsdPerMillionTokens", value));

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(23.78973m, result.MonthlyUsd);
    }

    [Theory]
    [InlineData("79228162514264337593543950336")]
    [InlineData("8.0000000000000000000000000001")]
    [InlineData("1.00000000000000000000000000001")]
    [InlineData("0.12345678901234567890123456789012")]
    [InlineData("1e-29")]
    [InlineData("8e28")]
    [InlineData("-1")]
    public void AValueADecimalWouldRoundOrOverflowIsAnInvalidPrice(string value)
    {
        var result = Evaluate(WithUnusedModelEntry("InputUsdPerMillionTokens", value));

        Assert.Equal(CostRejection.InvalidPrice, result.Reason);
        Assert.Equal("CostProjection:Prices:3:InputUsdPerMillionTokens", result.Setting);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
    }

    public static TheoryData<string, string?, string> UnusedModelRejections() => new()
    {
        { "InputUsdPerMillionTokens", "-1", CostRejection.InvalidPrice },
        { "InputUsdPerMillionTokens", "0", CostRejection.InvalidPrice },
        { "InputUsdPerMillionTokens", null, CostRejection.InvalidPrice },
        { "OutputUsdPerMillionTokens", "NaN", CostRejection.InvalidPrice },
        { "OutputUsdPerMillionTokens", "0", CostRejection.InvalidPrice },
        { "RequestOverheadTokens", "-5", CostRejection.InvalidPrice },
        { "RequestUsd", null, CostRejection.InvalidPrice },
        { "TokenBound", "tokenizer", CostRejection.UnsupportedTokenBound },
        { "Coverage", null, CostRejection.UncoveredCharge },
    };

    [Theory]
    [MemberData(nameof(UnusedModelRejections))]
    public void AnInvalidPriceEntryForAModelNoStepUsesStillGivesNoApproval(string field, string? value, string reason)
    {
        var result = Evaluate(WithUnusedModelEntry(field, value));

        Assert.Equal(reason, result.Reason);
        Assert.Equal($"CostProjection:Prices:3:{field}", result.Setting);
        Assert.Null(result.AssumptionsHash);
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
    /// Settings whose monthly total is 0.93 + 0.01 × <paramref name="rescored"/>, every token rate positive:
    /// extraction 31 requests (1 a day, 1 attempt) of 10000 input and 1000 output tokens at 1 USD per million = 0.011 each,
    /// 0.341; ranking 31 requests plus one CV replacement rescoring <paramref name="rescored"/> offers, each 1000 input and
    /// 500 output tokens at 1 USD per million plus RequestUsd 0.0085 = 0.01; embeddings 1 input of 2000 tokens a day at
    /// 1 USD per million plus RequestUsd 0.001 = 0.003 per snapshot attempt × 93 = 0.279. No overhead anywhere.
    /// </summary>
    private static Dictionary<string, string?> RoundTotal(int rescored) => With(
        ("Extraction:MaxAttempts", "1"),
        ("Ranking:MaxAttempts", "1"),
        ("Llm:Limits:Ranking:MaxInputTokens", "1000"),
        ("Llm:Limits:Ranking:MaxOutputTokens", "500"),
        ("CostProjection:Volumes:ExtractedOffersPerDay", "1"),
        ("CostProjection:Volumes:RankedOffersPerDay", "1"),
        ("CostProjection:Volumes:EmbeddedInputsPerDay", "1"),
        ("CostProjection:Volumes:CvReplacementsPerMonth", "1"),
        ("CostProjection:Volumes:OffersRescoredPerCvReplacement", rescored.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ("CostProjection:Prices:0:InputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:0:OutputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:0:RequestOverheadTokens", "0"),
        ("CostProjection:Prices:0:RequestUsd", "0"),
        ("CostProjection:Prices:1:InputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:1:OutputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:1:RequestOverheadTokens", "0"),
        ("CostProjection:Prices:1:RequestUsd", "0.0085"),
        ("CostProjection:Prices:2:InputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:2:RequestOverheadTokens", "0"),
        ("CostProjection:Prices:2:RequestUsd", "0.001"));

    [Theory]
    [InlineData(2307, "24.00", true, false)]
    [InlineData(2308, "24.01", true, true)]
    [InlineData(2907, "30.00", true, true)]
    [InlineData(2908, "30.01", false, true)]
    public void TheWarningStartsAboveTwentyFourDollarsAndApprovalEndsAboveThirty(int rescored, string total, bool approved, bool warning)
    {
        var expected = decimal.Parse(total, System.Globalization.CultureInfo.InvariantCulture);

        var result = Evaluate(RoundTotal(rescored));

        Assert.Equal(expected, result.MonthlyUsd);
        Assert.Equal(approved, result.Approved);
        Assert.Equal(warning, result.Warning);
        if (!approved)
        {
            Assert.Equal(CostRejection.OverBudget, result.Reason);
        }
    }

    [Fact]
    public void ExactlyThirtyDollarsPlusAChargeBelowDecimalPrecisionIsOverBudget()
    {
        // Extraction's input rate 1 + 1e-27 USD per million: each of the 31 requests sends 10000 input tokens, so the
        // month costs 31 × 10000 × 1e-27 / 1e6 = 3.1e-28 USD more than the exact $30.00 of RoundTotal(2907). A decimal
        // product 10000 × 1.000000000000000000000000001 needs 32 digits and would round that charge away.
        var result = Evaluate(Changed(RoundTotal(2907), "CostProjection:Prices:0:InputUsdPerMillionTokens", "1.000000000000000000000000001"));

        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.False(result.Approved);
        Assert.True(result.MonthlyUsd > 30m);
        Assert.True(Step(result, "extraction").Usd > 0.341m);
    }

    [Fact]
    public void ExactlyTwentyFourDollarsPlusAChargeBelowDecimalPrecisionWarns()
    {
        var result = Evaluate(Changed(RoundTotal(2307), "CostProjection:Prices:0:InputUsdPerMillionTokens", "1.000000000000000000000000001"));

        Assert.True(result.Approved, result.Reason);
        Assert.True(result.Warning);
    }

    /// <summary>
    /// <see cref="RoundTotal"/> with the same exact total, part of it in fractional overhead charges: extraction's input
    /// rate 0.5 with overhead 1e-28 tokens and RequestUsd 0.0079995 (each request 0.0139995 + 5e-35 USD, 31 of them
    /// 0.4339845 + 1.55e-33); embeddings' input rate 0.5 with overhead 0.333… (28 threes) tokens (each snapshot attempt
    /// 0.002 + 1/6e-6 - 1/6e-34 USD, 93 of them 0.1860155 - 1.55e-33). Together 0.62, exactly as in RoundTotal.
    /// </summary>
    private static Dictionary<string, string?> FractionalOverheadTotal(int rescored)
    {
        var settings = RoundTotal(rescored);
        settings["CostProjection:Prices:0:InputUsdPerMillionTokens"] = "0.5";
        settings["CostProjection:Prices:0:RequestOverheadTokens"] = "1e-28";
        settings["CostProjection:Prices:0:RequestUsd"] = "0.0079995";
        settings["CostProjection:Prices:2:InputUsdPerMillionTokens"] = "0.5";
        settings["CostProjection:Prices:2:RequestOverheadTokens"] = "0.3333333333333333333333333333";
        return settings;
    }

    [Fact]
    public void AnExactThirtyDollarTotalWithFractionalOverheadChargesIsApprovedNotRoundedOverTheBudget()
    {
        var result = Evaluate(FractionalOverheadTotal(2907));

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(30m, result.MonthlyUsd);
        Assert.True(result.Warning);
    }

    [Fact]
    public void AnExactTwentyFourDollarTotalWithFractionalOverheadChargesHasNoWarning()
    {
        var result = Evaluate(FractionalOverheadTotal(2307));

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(24m, result.MonthlyUsd);
        Assert.False(result.Warning);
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
    public void ChangingALowerDuplicatePriceDeclarationChangesTheHashButNotTheProjection()
    {
        // A second, lower entry for the ranking model: the maxima (and so the projection) stay those of entry 1.
        Dictionary<string, string?> WithLowerDuplicate(string input) => With(
            ("CostProjection:Prices:3:Model", RankModel),
            ("CostProjection:Prices:3:InputUsdPerMillionTokens", input),
            ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "2"),
            ("CostProjection:Prices:3:RequestOverheadTokens", "50"),
            ("CostProjection:Prices:3:RequestUsd", "0"),
            ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
            ("CostProjection:Prices:3:Coverage", "all-charges"));

        var first = Evaluate(WithLowerDuplicate("0.5"));
        var second = Evaluate(WithLowerDuplicate("0.6"));

        Assert.Equal(23.78973m, first.MonthlyUsd);
        Assert.Equal(first.MonthlyUsd, second.MonthlyUsd);
        Assert.NotEqual(first.AssumptionsHash, second.AssumptionsHash);
        Assert.NotEqual(Evaluate(Baseline()).AssumptionsHash, first.AssumptionsHash);
    }

    [Fact]
    public void APriceThatChangesWhileTheProjectionRunsIsReadOnceSoTheHashNamesThePricesTheTotalUsed()
    {
        // A configuration reload mid-evaluation: the first read of ranking's input rate sees 1, every later read 2.
        var reloading = new ConfigurationBuilder()
            .Add(new ChangingAfterFirstReadSource(Baseline(), "CostProjection:Prices:1:InputUsdPerMillionTokens", "2"))
            .Build();
        var atOne = Evaluate(Baseline());
        var atTwo = Evaluate(With(("CostProjection:Prices:1:InputUsdPerMillionTokens", "2")));

        var result = CostProjection.Evaluate(reloading);

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(atOne.MonthlyUsd, result.MonthlyUsd);
        Assert.Equal(atOne.AssumptionsHash, result.AssumptionsHash);
        Assert.NotEqual(atTwo.AssumptionsHash, result.AssumptionsHash);
    }

    /// <summary>In-memory settings where one key answers its original value once and <c>later</c> from then on.</summary>
    private sealed class ChangingAfterFirstReadSource(Dictionary<string, string?> settings, string key, string later) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(settings, key, later);

        private sealed class Provider(Dictionary<string, string?> settings, string key, string later) : ConfigurationProvider
        {
            private int reads;

            public override void Load() => Data = new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase);

            public override bool TryGet(string requested, out string? value)
            {
                var found = base.TryGet(requested, out value);
                if (found && string.Equals(requested, key, StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref reads) > 1)
                {
                    value = later;
                }

                return found;
            }
        }
    }

    [Fact]
    public void ChangingAValidPriceOfAModelNoStepUsesChangesTheHashButNotTheProjection()
    {
        var first = Evaluate(WithUnusedModelEntry());
        var second = Evaluate(WithUnusedModelEntry("InputUsdPerMillionTokens", "0.4"));

        Assert.True(second.Approved, second.Reason);
        Assert.Equal(first.MonthlyUsd, second.MonthlyUsd);
        Assert.NotEqual(first.AssumptionsHash, second.AssumptionsHash);
        Assert.NotEqual(Evaluate(Baseline()).AssumptionsHash, first.AssumptionsHash);
    }

    // ---- M1-T4 AC13, AC14, AC15: the screening cascade -----------------------------------------------------------

    /// <summary>
    /// The baseline with the cascade on: a pinned screening model, both screening limits and its price entry
    /// (input 0.1, output 0.4, overhead 100, RequestUsd 0).
    /// </summary>
    private static Dictionary<string, string?> WithCascade() => With(
        ("Ranking:Cascade:Enabled", "true"),
        ("Llm:Steps:Screening:Model", ScreenModel),
        ("Llm:Limits:Screening:MaxInputTokens", "20000"),
        ("Llm:Limits:Screening:MaxOutputTokens", "50"),
        ("CostProjection:Prices:3:Model", ScreenModel),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", "0.1"),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "0.4"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "100"),
        ("CostProjection:Prices:3:RequestUsd", "0"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"));

    [Fact]
    public void WithTheCascadeOnAScreeningStepIsAddedForEveryRankedAndRescoredOffer()
    {
        var result = Evaluate(WithCascade());

        Assert.True(result.Approved, result.Reason);
        // Screening: one call per ranked and per rescored offer, no retries: 10 × 31 + 2 × 5 = 320 requests;
        //   each (20000 + 100) × 0.1/1e6 + 50 × 0.4/1e6 + 0 = 0.00201 + 0.00002 = 0.00203 → 0.6496.
        Assert.Equal(new CostStepProjection("screening", 320, 0.6496m), Step(result, "screening"));
        var baseline = Evaluate(Baseline());
        Assert.Equal(Step(baseline, "extraction"), Step(result, "extraction"));
        Assert.Equal(Step(baseline, "ranking"), Step(result, "ranking"));
        Assert.Equal(Step(baseline, "rescoring"), Step(result, "rescoring"));
        Assert.Equal(Step(baseline, "embeddings"), Step(result, "embeddings"));
        Assert.Equal(24.43933m, result.MonthlyUsd);
        Assert.True(result.Warning);
        var off = Evaluate(With(("Ranking:Cascade:Enabled", "false")));
        // The same settings with the flag off carry the same price entry; only the cascade assumptions differ.
        var offWithSamePrices = Evaluate(Changed(WithCascade(), "Ranking:Cascade:Enabled", "false"));
        Assert.True(offWithSamePrices.Approved, offWithSamePrices.Reason);
        Assert.NotEqual(offWithSamePrices.AssumptionsHash, result.AssumptionsHash);
        Assert.NotEqual(off.AssumptionsHash, result.AssumptionsHash);
    }

    public static TheoryData<string, string?, string, string> CascadeRejections() => new()
    {
        { "Llm:Steps:Screening:Model", null, CostRejection.UnpinnedModel, "Llm:Steps:Screening:Model" },
        { "Llm:Steps:Screening:Model", "", CostRejection.UnpinnedModel, "Llm:Steps:Screening:Model" },
        { "Llm:Steps:Screening:Model", "@preset/screen", CostRejection.UnpinnedModel, "Llm:Steps:Screening:Model" },
        { "Llm:Steps:Screening:Model", "openrouter/auto", CostRejection.UnpinnedModel, "Llm:Steps:Screening:Model" },
        { "Llm:Steps:Screening:Model", "vendor-d/screen-1:online", CostRejection.UnsupportedRoute, "Llm:Steps:Screening:Model" },
        { "Llm:Limits:Screening:MaxInputTokens", null, CostRejection.InvalidLimit, "Llm:Limits:Screening:MaxInputTokens" },
        { "Llm:Limits:Screening:MaxOutputTokens", null, CostRejection.InvalidLimit, "Llm:Limits:Screening:MaxOutputTokens" },
        { "Llm:Limits:Screening:MaxInputTokens", "0", CostRejection.InvalidLimit, "Llm:Limits:Screening:MaxInputTokens" },
        { "Llm:Limits:Screening:MaxOutputTokens", "lots", CostRejection.InvalidLimit, "Llm:Limits:Screening:MaxOutputTokens" },
        { "Llm:Limits:Screening:MaxInputTokens", "", CostRejection.InvalidLimit, "Llm:Limits:Screening:MaxInputTokens" },
        { "Ranking:Cascade:Enabled", "yes", CostRejection.InvalidCascade, "Ranking:Cascade:Enabled" },
        { "Ranking:Cascade:Enabled", "", CostRejection.InvalidCascade, "Ranking:Cascade:Enabled" },
    };

    [Theory]
    [MemberData(nameof(CascadeRejections))]
    public void WithTheCascadeOnAnInvalidOrUnpricedScreeningSettingGivesItsReasonAndNoApproval(string key, string? value, string reason, string setting)
    {
        var result = Evaluate(WithCascadeWith(key, value));

        Assert.Equal(reason, result.Reason);
        Assert.Equal(setting, result.Setting);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
    }

    private static Dictionary<string, string?> WithCascadeWith(string key, string? value)
    {
        var settings = WithCascade();
        if (value is null)
        {
            settings.Remove(key);
        }
        else
        {
            settings[key] = value;
        }

        return settings;
    }

    [Fact]
    public void WithTheCascadeOnAScreeningModelWithoutAPriceGivesMissingPrice()
    {
        var settings = WithCascade();
        foreach (var field in new[] { "Model", "InputUsdPerMillionTokens", "OutputUsdPerMillionTokens", "RequestOverheadTokens", "RequestUsd", "TokenBound", "Coverage" })
        {
            settings.Remove($"CostProjection:Prices:3:{field}");
        }

        var result = Evaluate(settings);

        Assert.Equal(CostRejection.MissingPrice, result.Reason);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void WithTheCascadeAbsentOrOffStrayScreeningModelAndLimitSettingsChangeNeitherTheStepsNorTheHash(string? enabled)
    {
        var settings = With(
            ("Ranking:Cascade:Enabled", enabled),
            ("Llm:Steps:Screening:Model", ScreenModel),
            ("Llm:Limits:Screening:MaxInputTokens", "20000"),
            ("Llm:Limits:Screening:MaxOutputTokens", "50"));

        var result = Evaluate(settings);
        var baseline = Evaluate(Baseline());

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(baseline.Steps, result.Steps);
        Assert.Equal(baseline.MonthlyUsd, result.MonthlyUsd);
        Assert.Equal(baseline.AssumptionsHash, result.AssumptionsHash);
        Assert.DoesNotContain(result.Steps, s => s.Step == "screening");
    }

    [Fact]
    public void WithTheCascadeOffAScreeningPriceEntryStillChangesTheHashButNotTheProjection()
    {
        var result = Evaluate(Changed(WithCascade(), "Ranking:Cascade:Enabled", "false"));
        var baseline = Evaluate(Baseline());

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(baseline.MonthlyUsd, result.MonthlyUsd);
        Assert.Equal(baseline.Steps, result.Steps);
        Assert.NotEqual(baseline.AssumptionsHash, result.AssumptionsHash);
    }

    // ---- M1-T3 AC16: the vector prefilter ------------------------------------------------------------------------

    [Fact]
    public void WithThePrefilterOnAPrefilterStepPricesTheProfileAndEveryDueCandidateBeforeTheCut()
    {
        var result = Evaluate(With(("Ranking:PrefilterTopN", "3")));

        Assert.True(result.Approved, result.Reason);
        // Requests: 31 profile + 31 × ceil(10/10) offer batches + 2 × (1 + ceil(5/10)) per CV replacement = 66.
        // Inputs: 31 × (1 + 10) + 2 × (1 + 5) = 353, each at the full 2000-token embedding limit:
        //   (353 × 2000 + 66 × 100) × 0.02/1e6 + 66 × 0.001 = 0.014252 + 0.066 = 0.080252.
        Assert.Equal(new CostStepProjection("prefilter", 66, 0.080252m), Step(result, "prefilter"));
        var baseline = Evaluate(Baseline());
        Assert.Equal(Step(baseline, "extraction"), Step(result, "extraction"));
        Assert.Equal(Step(baseline, "ranking"), Step(result, "ranking"));
        Assert.Equal(Step(baseline, "rescoring"), Step(result, "rescoring"));
        Assert.Equal(Step(baseline, "embeddings"), Step(result, "embeddings"));
        Assert.Equal(23.869982m, result.MonthlyUsd);
        Assert.NotEqual(baseline.AssumptionsHash, result.AssumptionsHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public void WithThePrefilterAbsentOrZeroTheStepsAndHashEqualTheBaseline(string? topN)
    {
        var result = Evaluate(With(("Ranking:PrefilterTopN", topN)));
        var baseline = Evaluate(Baseline());

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(baseline.Steps, result.Steps);
        Assert.Equal(baseline.MonthlyUsd, result.MonthlyUsd);
        Assert.Equal(baseline.AssumptionsHash, result.AssumptionsHash);
        Assert.DoesNotContain(result.Steps, s => s.Step == "prefilter");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("")]
    public void AnInvalidPrefilterTopNIsRejectedNamingTheSetting(string value)
    {
        var result = Evaluate(With(("Ranking:PrefilterTopN", value)));

        Assert.Equal(CostRejection.InvalidPrefilter, result.Reason);
        Assert.Equal("Ranking:PrefilterTopN", result.Setting);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
    }

    [Fact]
    public void PricingTheFullCandidatePoolBeforeTheCutPushesAnExactlyBudgetedProjectionOverBudget()
    {
        // RoundTotal(2907) is exactly $30.00 with the prefilter off. The volumes are upper bounds on the due
        // candidates before the prefilter (backlog and offers later Cut included), so turning it on prices
        // 31 × (1 + 1) + 1 × (1 + 2907) = 2970 inputs in 31 + 31 × ceil(1/10) + 1 × (1 + ceil(2907/10)) = 354
        // requests: 2970 × 2000 × 1/1e6 + 354 × 0.001 = 6.294 more, over the budget, with no approval hash.
        var off = Evaluate(RoundTotal(2907));
        Assert.True(off.Approved, off.Reason);
        Assert.Equal(30m, off.MonthlyUsd);

        var result = Evaluate(Changed(RoundTotal(2907), "Ranking:PrefilterTopN", "3"));

        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
        Assert.Equal(new CostStepProjection("prefilter", 354, 6.294m), Step(result, "prefilter"));
        Assert.Equal(36.294m, result.MonthlyUsd);
    }

    [Fact]
    public void ATopThreePrefilterPricesAllTenDailyAndFivePerReplacementDueOffersSoTheProjectionIsOverBudget()
    {
        // The baseline with ranking's flat RequestUsd at 0.00649: each ranking request (20000 + 200) × 1/1e6 + 500 × 4/1e6
        // + 0.00649 = 0.02869, so ranking 930 × 0.02869 = 26.6817 and rescoring 30 × 0.02869 = 0.8607. With extraction
        // 1.7484 and embeddings 0.63333 the prefilter-off month is 29.92413: approvable.
        var settings = With(
            ("CostProjection:Prices:1:RequestUsd", "0.00649"),
            ("Ranking:PrefilterTopN", null));
        var off = Evaluate(settings);
        Assert.True(off.Approved, off.Reason);
        Assert.Equal(29.92413m, off.MonthlyUsd);
        Assert.NotNull(off.AssumptionsHash);

        var result = Evaluate(Changed(settings, "Ranking:PrefilterTopN", "3"));

        // Top 3 of 10 daily and 5 per-replacement due offers: every due candidate is embedded before the cut, so the
        // prefilter step prices 31 × (1 + 10) + 2 × (1 + 5) = 353 inputs in 31 + 31 × 1 + 2 × (1 + 1) = 66 requests:
        // (353 × 2000 + 66 × 100) × 0.02/1e6 + 66 × 0.001 = 0.080252, total 30.004382, over the $30 budget.
        // Counterfactual: capping only the offer-embedding inputs at the top 3 would give 31 × (1 + 3) + 2 × (1 + 3) =
        // 132 inputs in the same 66 requests, (132 × 2000 + 6600) × 0.02/1e6 + 0.066 = 0.071412, total 29.995542:
        // wrongly approvable with every other charge unchanged.
        Assert.Equal(new CostStepProjection("prefilter", 66, 0.080252m), Step(result, "prefilter"));
        Assert.Equal(30.004382m, result.MonthlyUsd);
        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.False(result.Approved);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void TailoringOffPreservesThePreChangeHashEvenWithStrayLimits(string? model)
    {
        // Captured by running the code after the always-on board-setup step joined the hash (#268); before it the
        // baseline hash was 5f4ba194… (#88).
        const string BaselineHashOnMain = "da187a23d80588087bcad0ffb01ac16b87f8a3e5417f8de2f4104c574e2b2207";

        var baseline = Evaluate(Baseline());
        var result = Evaluate(With((TailoringModelSetting, model), (TailoringInputSetting, "not-needed")));

        Assert.Equal(BaselineHashOnMain, result.AssumptionsHash);
        Assert.Equal(baseline.Steps, result.Steps);
        Assert.Equal(23.78973m, result.MonthlyUsd);
        Assert.False(result.Warning);
        Assert.Null(result.TailoringAttemptsPerMonth);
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

    // ---- M1-T7: the criteria-judge step ---------------------------------------------------------------------------

    private const string JudgeModel = "vendor-f/judge-1";
    private const string JudgeModelSetting = "Llm:Steps:CriteriaJudge:Model";
    private const string JudgeInputSetting = "Llm:Limits:CriteriaJudge:MaxInputTokens";
    private const string JudgeOutputSetting = "Llm:Limits:CriteriaJudge:MaxOutputTokens";
    private const string JudgeVolumeSetting = "CostProjection:Volumes:JudgedOffersPerDay";

    /// <summary>
    /// The baseline with the criteria judge configured: a pinned model, both limits, 300 judged offers a day and its
    /// price entry (input 0.02, output 0.1, overhead 100, RequestUsd 0.00001).
    /// </summary>
    private static Dictionary<string, string?> WithCriteriaJudge() => With(
        (JudgeModelSetting, JudgeModel),
        (JudgeInputSetting, "16000"),
        (JudgeOutputSetting, "200"),
        (JudgeVolumeSetting, "300"),
        ("CostProjection:Prices:3:Model", JudgeModel),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", "0.02"),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "0.1"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "100"),
        ("CostProjection:Prices:3:RequestUsd", "0.00001"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"));

    [Fact]
    public void AConfiguredCriteriaJudgePricesEveryJudgedOfferOnceAtItsFullLimits()
    {
        var result = Evaluate(WithCriteriaJudge());

        Assert.True(result.Approved, result.Reason);
        // 300 × 31 = 9300 requests, never retried; each (16000 + 100) × 0.02/1e6 + 200 × 0.1/1e6 + 0.00001
        //   = 0.000322 + 0.00002 + 0.00001 = 0.000352 → 3.2736.
        Assert.Equal(new CostStepProjection("criteria-judge", 9300, 3.2736m), Step(result, "criteria-judge"));
        Assert.Equal(27.06333m, result.MonthlyUsd);
        var baseline = Evaluate(Baseline());
        Assert.Equal(baseline.Steps, result.Steps.Where(s => s.Step != "criteria-judge"));
    }

    [Fact]
    public void ACriteriaJudgeThatTakesTheTotalAboveTheBudgetIsOverBudgetWithNoHash()
    {
        // 1000 × 31 = 31000 requests × 0.000352 = 10.912; with the baseline 23.78973 that is 34.70173.
        var result = Evaluate(Changed(WithCriteriaJudge(), JudgeVolumeSetting, "1000"));

        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.Equal(new CostStepProjection("criteria-judge", 31000, 10.912m), Step(result, "criteria-judge"));
        Assert.Equal(34.70173m, result.MonthlyUsd);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(JudgeModelSetting, "vendor-f/judge-2")]
    [InlineData(JudgeInputSetting, "15999")]
    [InlineData(JudgeOutputSetting, "199")]
    [InlineData(JudgeVolumeSetting, "301")]
    public void ChangingAnyCriteriaJudgeAssumptionChangesTheHash(string key, string value)
    {
        // Both sides also price a second judge model the same way, so only the changed setting differs.
        Dictionary<string, string?> WithSecondJudgePrice()
        {
            var settings = WithCriteriaJudge();
            foreach (var field in new[] { "InputUsdPerMillionTokens", "OutputUsdPerMillionTokens", "RequestOverheadTokens", "RequestUsd", "TokenBound", "Coverage" })
            {
                settings[$"CostProjection:Prices:4:{field}"] = settings[$"CostProjection:Prices:3:{field}"];
            }

            settings["CostProjection:Prices:4:Model"] = "vendor-f/judge-2";
            return settings;
        }

        var configured = Evaluate(WithSecondJudgePrice());

        var changed = Evaluate(Changed(WithSecondJudgePrice(), key, value));

        Assert.True(changed.Approved, changed.Reason);
        Assert.NotNull(configured.AssumptionsHash);
        Assert.NotEqual(configured.AssumptionsHash, changed.AssumptionsHash);
    }

    [Fact]
    public void TurningTheCriteriaJudgeOnChangesTheHashOfTheBaseline()
    {
        var configured = Evaluate(WithCriteriaJudge());

        Assert.True(configured.Approved, configured.Reason);
        Assert.NotEqual(Evaluate(Baseline()).AssumptionsHash, configured.AssumptionsHash);
    }

    public static TheoryData<string, string?, string, string> CriteriaJudgeRejections() => new()
    {
        { JudgeModelSetting, "vendor-f/unpriced", CostRejection.MissingPrice, "CostProjection:Prices" },
        { JudgeModelSetting, "@preset/judge", CostRejection.UnpinnedModel, JudgeModelSetting },
        { JudgeModelSetting, "openrouter/auto", CostRejection.UnpinnedModel, JudgeModelSetting },
        { JudgeModelSetting, "vendor-f/judge-1:online", CostRejection.UnsupportedRoute, JudgeModelSetting },
        { JudgeVolumeSetting, null, CostRejection.InvalidVolume, JudgeVolumeSetting },
        { JudgeVolumeSetting, "", CostRejection.InvalidVolume, JudgeVolumeSetting },
        { JudgeVolumeSetting, "0", CostRejection.InvalidVolume, JudgeVolumeSetting },
        { JudgeVolumeSetting, "x", CostRejection.InvalidVolume, JudgeVolumeSetting },
        { JudgeVolumeSetting, "10000001", CostRejection.InvalidVolume, JudgeVolumeSetting },
        { JudgeInputSetting, null, CostRejection.InvalidLimit, JudgeInputSetting },
        { JudgeInputSetting, "0", CostRejection.InvalidLimit, JudgeInputSetting },
        { JudgeOutputSetting, null, CostRejection.InvalidLimit, JudgeOutputSetting },
        { JudgeOutputSetting, "0", CostRejection.InvalidLimit, JudgeOutputSetting },
    };

    [Theory]
    [MemberData(nameof(CriteriaJudgeRejections))]
    public void AConfiguredCriteriaJudgeRequiresEveryValidAssumption(string key, string? value, string reason, string setting)
    {
        var settings = WithCriteriaJudge();
        if (value is null)
        {
            settings.Remove(key);
        }
        else
        {
            settings[key] = value;
        }

        var result = Evaluate(settings);

        Assert.Equal(reason, result.Reason);
        Assert.Equal(setting, result.Setting);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void WithoutAJudgeModelTheProjectionAndHashAreTheBaselineEvenWithStrayJudgeSettings(string? model)
    {
        // The same pinned constant as TailoringOffPreservesThePreChangeHashEvenWithStrayLimits.
        const string BaselineHashOnMain = "da187a23d80588087bcad0ffb01ac16b87f8a3e5417f8de2f4104c574e2b2207";

        var baseline = Evaluate(Baseline());
        var result = Evaluate(With(
            (JudgeModelSetting, model), (JudgeVolumeSetting, "300"), (JudgeInputSetting, "not-needed"), (JudgeOutputSetting, "0")));

        Assert.Equal(BaselineHashOnMain, result.AssumptionsHash);
        Assert.Equal(baseline.Steps, result.Steps);
        Assert.Equal(23.78973m, result.MonthlyUsd);
        Assert.DoesNotContain(result.Steps, s => s.Step == "criteria-judge");
    }

    // ---- M1-T1 (#297): the application-helper step ----------------------------------------------------------------

    private const string HelperModel = "vendor-g/helper-1";
    private const string HelperModelSetting = "Llm:Steps:ApplicationHelper:Model";
    private const string HelperInputSetting = "Llm:Limits:ApplicationHelper:MaxInputTokens";
    private const string HelperOutputSetting = "Llm:Limits:ApplicationHelper:MaxOutputTokens";
    private const string HelperVolumeSetting = "CostProjection:Volumes:ApplicationHelperSubmitsPerMonth";

    /// <summary>The baseline plus a priced helper: 50 submits at 8000 input and 1000 output tokens.</summary>
    private static Dictionary<string, string?> WithApplicationHelper() => With(
        (HelperModelSetting, HelperModel),
        (HelperInputSetting, "8000"),
        (HelperOutputSetting, "1000"),
        (HelperVolumeSetting, "50"),
        ("CostProjection:Prices:5:Model", HelperModel),
        ("CostProjection:Prices:5:InputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:5:OutputUsdPerMillionTokens", "2"),
        ("CostProjection:Prices:5:RequestOverheadTokens", "200"),
        ("CostProjection:Prices:5:RequestUsd", "0.001"),
        ("CostProjection:Prices:5:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:5:Coverage", "all-charges"));

    [Fact]
    public void ApplicationHelperPricesEverySubmitAtTheFullCapsAndRecordsTheAllowance()
    {
        var settings = WithApplicationHelper();
        settings["CostProjection:Prices:6:Model"] = HelperModel;
        settings["CostProjection:Prices:6:InputUsdPerMillionTokens"] = "0.5";
        settings["CostProjection:Prices:6:OutputUsdPerMillionTokens"] = "4";
        settings["CostProjection:Prices:6:RequestOverheadTokens"] = "100";
        settings["CostProjection:Prices:6:RequestUsd"] = "0";
        settings["CostProjection:Prices:6:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:6:Coverage"] = "all-charges";

        var result = Evaluate(settings);

        Assert.True(result.Approved, result.Reason);
        // 50 × ((8000 + 200) × 1/1e6 + 1000 × 4/1e6 + 0.001) = 50 × 0.0132 = 0.66.
        Assert.Equal(new CostStepProjection("application-helper", 50, 0.66m), Step(result, "application-helper"));
        Assert.Equal(23.78973m + 0.66m, result.MonthlyUsd);
        Assert.Equal(50, result.ApplicationHelperSubmitsPerMonth);
    }

    [Fact]
    public void ApplicationHelperAloneByItsVolumeOptsInAndNeedsTheModel()
    {
        var settings = WithApplicationHelper();
        settings.Remove(HelperModelSetting);

        var result = Evaluate(settings);

        Assert.Equal(CostRejection.UnpinnedModel, result.Reason);
        Assert.Equal(HelperModelSetting, result.Setting);
    }

    [Theory]
    [InlineData(HelperModelSetting, " ", CostRejection.UnpinnedModel)]
    [InlineData(HelperModelSetting, "@preset/helper", CostRejection.UnpinnedModel)]
    [InlineData(HelperModelSetting, "vendor-g/helper-1:online", CostRejection.UnsupportedRoute)]
    [InlineData(HelperModelSetting, "vendor-g/unpriced", CostRejection.MissingPrice)]
    [InlineData(HelperInputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(HelperInputSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(HelperOutputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(HelperOutputSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(HelperVolumeSetting, null, CostRejection.InvalidVolume)]
    [InlineData(HelperVolumeSetting, "", CostRejection.InvalidVolume)]
    [InlineData(HelperVolumeSetting, "0", CostRejection.InvalidVolume)]
    [InlineData(HelperVolumeSetting, "10000001", CostRejection.InvalidVolume)]
    public void OptingIntoTheApplicationHelperRequiresEveryValidAssumption(string key, string? value, string reason)
    {
        var settings = WithApplicationHelper();
        settings[key] = value;

        var result = Evaluate(settings);

        Assert.Equal(reason, result.Reason);
        Assert.Equal(reason == CostRejection.MissingPrice ? CostProjection.PricesSection : key, result.Setting);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void ApplicationHelperOffPreservesThePreChangeHashEvenWithStrayLimits(string? model)
    {
        // The same pinned constant as TailoringOffPreservesThePreChangeHashEvenWithStrayLimits.
        const string BaselineHashOnMain = "da187a23d80588087bcad0ffb01ac16b87f8a3e5417f8de2f4104c574e2b2207";

        var result = Evaluate(With((HelperModelSetting, model), (HelperInputSetting, "8000"), (HelperOutputSetting, "not-needed")));

        Assert.Equal(BaselineHashOnMain, result.AssumptionsHash);
        Assert.Equal(Evaluate(Baseline()).Steps, result.Steps);
        Assert.Equal(23.78973m, result.MonthlyUsd);
        Assert.Null(result.ApplicationHelperSubmitsPerMonth);
    }

    [Fact]
    public void ApplicationHelperOffPreservesThePreChangeTailoringHash()
    {
        // Captured by running WithTailoring() before #297, with the always-on board-setup step (#268) at volume 0.
        const string TailoringHashOnMain = "6533f065a450387a1541839d41a7f902542c059cfbfffea310ed6b6689155635";

        var settings = WithTailoring();
        settings[HelperInputSetting] = "8000";

        var result = Evaluate(settings);

        Assert.Equal(TailoringHashOnMain, result.AssumptionsHash);
        Assert.Equal(26.95973m, result.MonthlyUsd);
        Assert.DoesNotContain(result.Steps, s => s.Step == "application-helper");
        Assert.Null(result.ApplicationHelperSubmitsPerMonth);
    }

    [Theory]
    [InlineData(HelperInputSetting, "8001")]
    [InlineData(HelperOutputSetting, "1001")]
    [InlineData(HelperVolumeSetting, "51")]
    public void EachHashedApplicationHelperAssumptionChangesTheHash(string key, string value)
    {
        var first = Evaluate(WithApplicationHelper());
        var second = Evaluate(Changed(WithApplicationHelper(), key, value));

        Assert.True(first.Approved && second.Approved);
        Assert.NotEqual(first.AssumptionsHash, second.AssumptionsHash);
    }

    [Fact]
    public void TheApplicationHelperModelChangesTheHash()
    {
        var other = Changed(Changed(WithApplicationHelper(), HelperModelSetting, "vendor-g/helper-2"), "CostProjection:Prices:6:Model", "vendor-g/helper-2");
        foreach (var field in new[] { "InputUsdPerMillionTokens", "OutputUsdPerMillionTokens", "RequestOverheadTokens", "RequestUsd", "TokenBound", "Coverage" })
        {
            other[$"CostProjection:Prices:6:{field}"] = other[$"CostProjection:Prices:5:{field}"];
        }

        // Both configurations declare both price entries, so only the helper model differs.
        var first = WithApplicationHelper();
        foreach (var (key, value) in other.Where(kv => kv.Key.StartsWith("CostProjection:Prices:6:", StringComparison.Ordinal)))
        {
            first[key] = value;
        }

        var a = Evaluate(first);
        var b = Evaluate(other);

        Assert.True(a.Approved && b.Approved, a.Reason ?? b.Reason);
        Assert.NotEqual(a.AssumptionsHash, b.AssumptionsHash);
    }

    // ---- M1-T1 (#299): the /ask market-question and source-filter blocks -------------------------------------------

    private const string MarketVolumeSetting = "CostProjection:Volumes:MarketQuestionsPerMonth";
    private const string SourceFilterVolumeSetting = "CostProjection:Volumes:SourceFilterCallsPerMonth";
    private const string ClassifyModelSetting = "Llm:Steps:MarketClassify:Model";
    private const string FiltersModelSetting = "Llm:Steps:MarketFilters:Model";
    private const string RerankModelSetting = "Llm:Steps:MarketRerank:Model";
    private const string AnswerModelSetting = "Llm:Steps:MarketAnswer:Model";
    private const string ClassifyInputSetting = "Llm:Limits:MarketClassify:MaxInputTokens";
    private const string ClassifyOutputSetting = "Llm:Limits:MarketClassify:MaxOutputTokens";
    private const string FiltersInputSetting = "Llm:Limits:MarketFilters:MaxInputTokens";
    private const string FiltersOutputSetting = "Llm:Limits:MarketFilters:MaxOutputTokens";
    private const string RerankInputSetting = "Llm:Limits:MarketRerank:MaxInputTokens";
    private const string RerankOutputSetting = "Llm:Limits:MarketRerank:MaxOutputTokens";
    private const string AnswerInputSetting = "Llm:Limits:MarketAnswer:MaxInputTokens";
    private const string AnswerOutputSetting = "Llm:Limits:MarketAnswer:MaxOutputTokens";
    private const string SourceFilterModelSetting = "Llm:Steps:SourceFilter:Model";
    private const string SourceFilterInputSetting = "Llm:Limits:SourceFilter:MaxInputTokens";
    private const string SourceFilterOutputSetting = "Llm:Limits:SourceFilter:MaxOutputTokens";
    private const string MarketCheapModel = "vendor-h/market-small";
    private const string MarketAnswerModel = "vendor-h/market-large";
    private const string SourceFilterModel = "vendor-i/filter-1";

    private static (string Key, string? Value)[] Price(int index, string model, string input, string output, string overhead, string requestUsd) =>
    [
        ($"CostProjection:Prices:{index}:Model", model),
        ($"CostProjection:Prices:{index}:InputUsdPerMillionTokens", input),
        ($"CostProjection:Prices:{index}:OutputUsdPerMillionTokens", output),
        ($"CostProjection:Prices:{index}:RequestOverheadTokens", overhead),
        ($"CostProjection:Prices:{index}:RequestUsd", requestUsd),
        ($"CostProjection:Prices:{index}:TokenBound", "utf8-bytes"),
        ($"CostProjection:Prices:{index}:Coverage", "all-charges"),
    ];

    /// <summary>
    /// The market models and limits without the volume: classify, filters and rerank share the cheap model
    /// (1 $/M in, 2 $/M out, 100 overhead, no request fee), answer uses the large one (2 $/M in, 10 $/M out, 100
    /// overhead, 0.001 a request).
    /// </summary>
    private static (string Key, string? Value)[] MarketModelsAndLimits() =>
    [
        (ClassifyModelSetting, MarketCheapModel),
        (FiltersModelSetting, MarketCheapModel),
        (RerankModelSetting, MarketCheapModel),
        (AnswerModelSetting, MarketAnswerModel),
        (ClassifyInputSetting, "4000"),
        (ClassifyOutputSetting, "100"),
        (FiltersInputSetting, "4000"),
        (FiltersOutputSetting, "400"),
        (RerankInputSetting, "10000"),
        (RerankOutputSetting, "500"),
        (AnswerInputSetting, "30000"),
        (AnswerOutputSetting, "2000"),
        .. Price(7, MarketCheapModel, "1", "2", "100", "0"),
        .. Price(8, MarketAnswerModel, "2", "10", "100", "0.001"),
    ];

    /// <summary>The baseline plus the market block with 50 questions a month.</summary>
    private static Dictionary<string, string?> WithMarketQuestions() => With([.. MarketModelsAndLimits(), (MarketVolumeSetting, "50")]);

    /// <summary>The source-filter model (0.5 $/M in, 1.5 $/M out, 200 overhead, 0.0005 a request) and limits without the volume.</summary>
    private static (string Key, string? Value)[] SourceFilterModelAndLimits() =>
    [
        (SourceFilterModelSetting, SourceFilterModel),
        (SourceFilterInputSetting, "16000"),
        (SourceFilterOutputSetting, "1000"),
        .. Price(9, SourceFilterModel, "0.5", "1.5", "200", "0.0005"),
    ];

    /// <summary>The baseline plus the source-filter block with 20 calls a month.</summary>
    private static Dictionary<string, string?> WithSourceFilterCalls() => With([.. SourceFilterModelAndLimits(), (SourceFilterVolumeSetting, "20")]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithNeitherVolumeTheBaselineKeepsItsStepsTotalAndHashEvenWithMarketAndSourceFilterModels(bool withModels)
    {
        // The same pinned constant as TailoringOffPreservesThePreChangeHashEvenWithStrayLimits.
        const string BaselineHashOnMain = "da187a23d80588087bcad0ffb01ac16b87f8a3e5417f8de2f4104c574e2b2207";
        var baselineSteps = Evaluate(Baseline()).Steps;
        var settings = withModels ? With([.. MarketModelsAndLimits(), .. SourceFilterModelAndLimits()]) : Baseline();
        if (withModels)
        {
            // Unhashed price entries would change the hash on their own; leave only the models and limits.
            foreach (var key in settings.Keys.Where(k => k.StartsWith("CostProjection:Prices:7", StringComparison.Ordinal)
                || k.StartsWith("CostProjection:Prices:8", StringComparison.Ordinal)
                || k.StartsWith("CostProjection:Prices:9", StringComparison.Ordinal)).ToList())
            {
                settings.Remove(key);
            }
        }

        var result = Evaluate(settings);

        Assert.Equal(BaselineHashOnMain, result.AssumptionsHash);
        Assert.Equal(baselineSteps, result.Steps);
        Assert.Equal(23.78973m, result.MonthlyUsd);
        Assert.Null(result.MarketQuestionsPerMonth);
        Assert.Null(result.SourceFilterCallsPerMonth);
    }

    [Fact]
    public void WithNeitherVolumeTheTailoringConfigurationKeepsItsHash()
    {
        // Captured by running WithTailoring() on main before #297 (see ApplicationHelperOffPreservesThePreChangeTailoringHash).
        const string TailoringHashOnMain = "6533f065a450387a1541839d41a7f902542c059cfbfffea310ed6b6689155635";
        var settings = WithTailoring();
        settings[ClassifyModelSetting] = MarketCheapModel;
        settings[SourceFilterModelSetting] = SourceFilterModel;
        settings[SourceFilterInputSetting] = "16000";

        var result = Evaluate(settings);

        Assert.Equal(TailoringHashOnMain, result.AssumptionsHash);
        Assert.Equal(26.95973m, result.MonthlyUsd);
        Assert.Null(result.MarketQuestionsPerMonth);
        Assert.Null(result.SourceFilterCallsPerMonth);
    }

    [Fact]
    public void MarketQuestionsPriceEveryStepAndTheQueryEmbeddingAtFullLimitsAndRecordTheAllowance()
    {
        var result = Evaluate(WithMarketQuestions());

        Assert.True(result.Approved, result.Reason);
        // classify: 50 × ((4000 + 100) × 1/1e6 + 100 × 2/1e6) = 50 × 0.0043 = 0.215.
        Assert.Equal(new CostStepProjection("market-classify", 50, 0.215m), Step(result, "market-classify"));
        // filters: 50 × (4100 × 1/1e6 + 400 × 2/1e6) = 50 × 0.0049 = 0.245.
        Assert.Equal(new CostStepProjection("market-filters", 50, 0.245m), Step(result, "market-filters"));
        // rerank: 50 × (10100 × 1/1e6 + 500 × 2/1e6) = 50 × 0.0111 = 0.555.
        Assert.Equal(new CostStepProjection("market-rerank", 50, 0.555m), Step(result, "market-rerank"));
        // answer: 50 × (30100 × 2/1e6 + 2000 × 10/1e6 + 0.001) = 50 × 0.0812 = 4.06.
        Assert.Equal(new CostStepProjection("market-answer", 50, 4.06m), Step(result, "market-answer"));
        // embedding: 50 × ((2000 + 100) × 0.02/1e6 + 0.001) = 50 × 0.001042 = 0.0521.
        Assert.Equal(new CostStepProjection("market-embedding", 50, 0.0521m), Step(result, "market-embedding"));
        Assert.Equal(23.78973m + 0.215m + 0.245m + 0.555m + 4.06m + 0.0521m, result.MonthlyUsd);
        Assert.Equal(50, result.MarketQuestionsPerMonth);
        Assert.Null(result.SourceFilterCallsPerMonth);
    }

    [Fact]
    public void SourceFilterCallsArePricedAtTheFullLimitsAndRecordTheAllowance()
    {
        var result = Evaluate(WithSourceFilterCalls());

        Assert.True(result.Approved, result.Reason);
        // 20 × ((16000 + 200) × 0.5/1e6 + 1000 × 1.5/1e6 + 0.0005) = 20 × 0.0101 = 0.202.
        Assert.Equal(new CostStepProjection("source-filter", 20, 0.202m), Step(result, "source-filter"));
        Assert.Equal(23.78973m + 0.202m, result.MonthlyUsd);
        Assert.Equal(20, result.SourceFilterCallsPerMonth);
        Assert.Null(result.MarketQuestionsPerMonth);
    }

    [Fact]
    public void BothBlocksTogetherAddTheirStepsAndAllowances()
    {
        var settings = WithMarketQuestions();
        foreach (var (key, value) in SourceFilterModelAndLimits())
        {
            settings[key] = value;
        }

        settings[SourceFilterVolumeSetting] = "20";

        var result = Evaluate(settings);

        Assert.True(result.Approved, result.Reason);
        Assert.Equal(23.78973m + 5.1271m + 0.202m, result.MonthlyUsd);
        Assert.Equal(50, result.MarketQuestionsPerMonth);
        Assert.Equal(20, result.SourceFilterCallsPerMonth);
    }

    [Theory]
    [InlineData(ClassifyModelSetting, " ", CostRejection.UnpinnedModel)]
    [InlineData(FiltersModelSetting, null, CostRejection.UnpinnedModel)]
    [InlineData(RerankModelSetting, "@preset/market", CostRejection.UnpinnedModel)]
    [InlineData(AnswerModelSetting, "vendor-h/market-large:online", CostRejection.UnsupportedRoute)]
    [InlineData(AnswerModelSetting, "vendor-h/unpriced", CostRejection.MissingPrice)]
    [InlineData(ClassifyInputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(FiltersOutputSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(RerankInputSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(AnswerOutputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(MarketVolumeSetting, "", CostRejection.InvalidVolume)]
    [InlineData(MarketVolumeSetting, "0", CostRejection.InvalidVolume)]
    [InlineData(MarketVolumeSetting, "10000001", CostRejection.InvalidVolume)]
    public void OptingIntoMarketQuestionsRequiresEveryValidAssumption(string key, string? value, string reason)
    {
        var settings = WithMarketQuestions();
        settings[key] = value;

        var result = Evaluate(settings);

        Assert.Equal(reason, result.Reason);
        Assert.Equal(reason == CostRejection.MissingPrice ? CostProjection.PricesSection : key, result.Setting);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(SourceFilterModelSetting, " ", CostRejection.UnpinnedModel)]
    [InlineData(SourceFilterModelSetting, "@preset/filter", CostRejection.UnpinnedModel)]
    [InlineData(SourceFilterModelSetting, "vendor-i/filter-1:free", CostRejection.UnsupportedRoute)]
    [InlineData(SourceFilterModelSetting, "vendor-i/unpriced", CostRejection.MissingPrice)]
    [InlineData(SourceFilterInputSetting, null, CostRejection.InvalidLimit)]
    [InlineData(SourceFilterOutputSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(SourceFilterVolumeSetting, "", CostRejection.InvalidVolume)]
    [InlineData(SourceFilterVolumeSetting, "0", CostRejection.InvalidVolume)]
    [InlineData(SourceFilterVolumeSetting, "10000001", CostRejection.InvalidVolume)]
    public void OptingIntoSourceFilterCallsRequiresEveryValidAssumption(string key, string? value, string reason)
    {
        var settings = WithSourceFilterCalls();
        settings[key] = value;

        var result = Evaluate(settings);

        Assert.Equal(reason, result.Reason);
        Assert.Equal(reason == CostRejection.MissingPrice ? CostProjection.PricesSection : key, result.Setting);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(MarketVolumeSetting, "51")]
    [InlineData(ClassifyInputSetting, "4001")]
    [InlineData(ClassifyOutputSetting, "101")]
    [InlineData(FiltersInputSetting, "4001")]
    [InlineData(FiltersOutputSetting, "401")]
    [InlineData(RerankInputSetting, "10001")]
    [InlineData(RerankOutputSetting, "501")]
    [InlineData(AnswerInputSetting, "30001")]
    [InlineData(AnswerOutputSetting, "2001")]
    [InlineData(ClassifyModelSetting, MarketAnswerModel)]
    [InlineData(FiltersModelSetting, MarketAnswerModel)]
    [InlineData(RerankModelSetting, MarketAnswerModel)]
    [InlineData(AnswerModelSetting, MarketCheapModel)]
    public void EachHashedMarketAssumptionChangesTheHash(string key, string value)
    {
        // Both price entries are declared in both configurations, so a model swap changes only the model line.
        var first = Evaluate(WithMarketQuestions());
        var second = Evaluate(Changed(WithMarketQuestions(), key, value));

        Assert.True(first.Approved && second.Approved, first.Reason ?? second.Reason);
        Assert.NotEqual(first.AssumptionsHash, second.AssumptionsHash);
    }

    [Theory]
    [InlineData(SourceFilterVolumeSetting, "21")]
    [InlineData(SourceFilterInputSetting, "16001")]
    [InlineData(SourceFilterOutputSetting, "1001")]
    public void EachHashedSourceFilterAssumptionChangesTheHash(string key, string value)
    {
        var first = Evaluate(WithSourceFilterCalls());
        var second = Evaluate(Changed(WithSourceFilterCalls(), key, value));

        Assert.True(first.Approved && second.Approved);
        Assert.NotEqual(first.AssumptionsHash, second.AssumptionsHash);
    }

    [Fact]
    public void TheSourceFilterModelChangesTheHash()
    {
        // Both configurations declare both price entries, so only the source-filter model differs.
        var first = WithSourceFilterCalls();
        foreach (var (key, value) in Price(10, "vendor-i/filter-2", "0.5", "1.5", "200", "0.0005"))
        {
            first[key] = value;
        }

        var other = new Dictionary<string, string?>(first) { [SourceFilterModelSetting] = "vendor-i/filter-2" };

        var a = Evaluate(first);
        var b = Evaluate(other);

        Assert.True(a.Approved && b.Approved, a.Reason ?? b.Reason);
        Assert.NotEqual(a.AssumptionsHash, b.AssumptionsHash);
    }

    [Fact]
    public void TurningEitherBlockOnChangesTheBaselineHash()
    {
        var baseline = Evaluate(With([.. MarketModelsAndLimits(), .. SourceFilterModelAndLimits()])).AssumptionsHash;

        Assert.NotEqual(baseline, Evaluate(With([.. MarketModelsAndLimits(), .. SourceFilterModelAndLimits(), (MarketVolumeSetting, "50")])).AssumptionsHash);
        Assert.NotEqual(baseline, Evaluate(With([.. MarketModelsAndLimits(), .. SourceFilterModelAndLimits(), (SourceFilterVolumeSetting, "20")])).AssumptionsHash);
    }

    [Theory]
    [InlineData(MarketVolumeSetting, "1000")]
    [InlineData(SourceFilterVolumeSetting, "2000")]
    public void ABlockThatTakesTheTotalAboveTheBudgetIsOverBudgetWithNoHash(string key, string value)
    {
        // 1000 questions add 102.542 USD and 2000 source-filter calls 20.2 USD, each above what the 30 USD budget leaves.
        var settings = With([.. MarketModelsAndLimits(), .. SourceFilterModelAndLimits(), (key, value)]);

        var result = Evaluate(settings);

        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.Null(result.AssumptionsHash);
        Assert.NotEmpty(result.Steps);
        Assert.True(result.MonthlyUsd > 30m);
        Assert.Null(result.MarketQuestionsPerMonth);
        Assert.Null(result.SourceFilterCallsPerMonth);
    }

    // ---- #268: the board-setup step -------------------------------------------------------------------------------

    private const string BoardSetupsSetting = "CostProjection:Volumes:BoardSetupsPerMonth";
    private const string BoardSetupMaxCallsSetting = "Llm:Limits:BoardSetup:MaxCalls";
    private const string BoardSetupMaxUsdSetting = "Llm:Limits:BoardSetup:MaxUsd";

    private static Dictionary<string, string?> WithBoardSetups() => With(
        (BoardSetupsSetting, "4"), (BoardSetupMaxCallsSetting, "30"), (BoardSetupMaxUsdSetting, "0.25"));

    [Fact]
    public void TheBoardSetupStepPricesEverySetupAtItsFullCallAndUsdCaps()
    {
        var result = Evaluate(WithBoardSetups());

        Assert.True(result.Approved, result.Reason);
        // 4 setups × 30 calls = 120 requests; 4 × 0.25 USD = 1.00.
        Assert.Equal(new CostStepProjection("board-setup", 120, 1.00m), Step(result, "board-setup"));
        Assert.Equal(24.78973m, result.MonthlyUsd);
    }

    [Fact]
    public void WithoutBoardSetupSettingsTheStepUsesTheDefaults()
    {
        var result = Evaluate(With((BoardSetupsSetting, null)));

        Assert.True(result.Approved, result.Reason);
        // 4 setups × 30 calls, 4 × 0.20 USD.
        Assert.Equal(new CostStepProjection("board-setup", 120, 0.80m), Step(result, "board-setup"));
        Assert.Equal(24.58973m, result.MonthlyUsd);
    }

    [Fact]
    public void ZeroBoardSetupsAMonthListsTheStepAtZero()
    {
        var result = Evaluate(Baseline());

        Assert.Equal(new CostStepProjection("board-setup", 0, 0m), Step(result, "board-setup"));
    }

    [Theory]
    [InlineData(BoardSetupsSetting, "5")]
    [InlineData(BoardSetupMaxCallsSetting, "31")]
    [InlineData(BoardSetupMaxUsdSetting, "0.26")]
    public void ChangingAnyBoardSetupAssumptionChangesTheHash(string key, string value)
    {
        var configured = Evaluate(WithBoardSetups());

        var changed = Evaluate(Changed(WithBoardSetups(), key, value));

        Assert.True(changed.Approved, changed.Reason);
        Assert.NotNull(configured.AssumptionsHash);
        Assert.NotEqual(configured.AssumptionsHash, changed.AssumptionsHash);
    }

    [Fact]
    public void ABoardSetupStepThatTakesTheTotalAboveTheBudgetIsOverBudgetWithNoHash()
    {
        // The other steps total 23.78973; 7 setups × 1.00 USD = 7.00 takes it to 30.78973.
        var result = Evaluate(With((BoardSetupsSetting, "7"), (BoardSetupMaxUsdSetting, "1")));

        Assert.Equal(CostRejection.OverBudget, result.Reason);
        Assert.Equal(new CostStepProjection("board-setup", 210, 7m), Step(result, "board-setup"));
        Assert.Equal(30.78973m, result.MonthlyUsd);
        Assert.Null(result.AssumptionsHash);
    }

    [Theory]
    [InlineData(BoardSetupsSetting, "", CostRejection.InvalidVolume)]
    [InlineData(BoardSetupsSetting, "x", CostRejection.InvalidVolume)]
    [InlineData(BoardSetupsSetting, "-1", CostRejection.InvalidVolume)]
    [InlineData(BoardSetupsSetting, "10000001", CostRejection.InvalidVolume)]
    [InlineData(BoardSetupMaxUsdSetting, "", CostRejection.InvalidLimit)]
    [InlineData(BoardSetupMaxUsdSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(BoardSetupMaxUsdSetting, "-0.1", CostRejection.InvalidLimit)]
    [InlineData(BoardSetupMaxUsdSetting, "abc", CostRejection.InvalidLimit)]
    [InlineData(BoardSetupMaxCallsSetting, "0", CostRejection.InvalidLimit)]
    [InlineData(BoardSetupMaxCallsSetting, "ten", CostRejection.InvalidLimit)]
    public void AnInvalidBoardSetupSettingIsRejectedAndNamed(string key, string value, string reason)
    {
        var result = Evaluate(Changed(WithBoardSetups(), key, value));

        Assert.Equal(reason, result.Reason);
        Assert.Equal(key, result.Setting);
        Assert.Null(result.AssumptionsHash);
    }
}
