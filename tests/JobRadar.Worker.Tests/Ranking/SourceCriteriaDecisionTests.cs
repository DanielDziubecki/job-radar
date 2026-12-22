using JobRadar.Core.Ingestion;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>The source-criteria decision: a source's salary floor and its stored check, applied in code (#245).</summary>
public sealed class SourceCriteriaDecisionTests
{
    /// <summary>The acceptance source: B2B and at least 100 PLN per hour.</summary>
    private static readonly SourceCriteria B2BAndHundredPerHour = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B"),
        new SourceCriterion("c2", SourceCriterionKind.SalaryFloor, "at least 100 PLN/h", new SalaryFloor(100m, "PLN", SalaryPeriod.Hour)),
    ]);

    private static readonly SourceCriteria B2BAndRemoteAndFloor = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B"),
        new SourceCriterion("c2", SourceCriterionKind.WorkMode, "fully remote"),
        new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "at least 100 PLN/h", new SalaryFloor(100m, "PLN", SalaryPeriod.Hour)),
    ]);

    private const string B2BMeets = """[{"criterion": "c1", "verdict": "meets", "probability": 0.95}]""";

    private static SalaryRange B2B(decimal min, decimal? max, string currency, SalaryPeriod period) => new("B2B", min, max, currency, period);

    [Fact]
    public void AMonthlyRateBelowAnHourlyFloorAfterConversionRejectsTheOffer()
    {
        // 12,000 PLN a month is 75 PLN an hour at 160 hours a month.
        var result = SourceCriteriaDecision.Evaluate([B2B(12_000m, 12_000m, "PLN", SalaryPeriod.Month)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.True(result.RejectedByFloor);
    }

    [Fact]
    public void AnHourlyRateAboveTheFloorPassesWithNoMarks()
    {
        var result = SourceCriteriaDecision.Evaluate([B2B(150m, 150m, "PLN", SalaryPeriod.Hour)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.False(result.RejectedByFloor);
        Assert.Empty(result.Marks);
    }

    [Fact]
    public void AnAmountEqualToTheFloorAfterConversionPasses()
    {
        // 16,000 PLN a month is exactly 100 PLN an hour.
        var result = SourceCriteriaDecision.Evaluate([B2B(16_000m, null, "PLN", SalaryPeriod.Month)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.False(result.RejectedByFloor);
    }

    [Fact]
    public void AnOfferWithNoSalaryRangesPasses()
    {
        var result = SourceCriteriaDecision.Evaluate([], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.False(result.RejectedByFloor);
        Assert.Empty(result.Marks);
    }

    [Fact]
    public void RangesOnlyInAnotherCurrencyAreNotComparableAndPass()
    {
        var result = SourceCriteriaDecision.Evaluate([B2B(10m, 20m, "EUR", SalaryPeriod.Hour)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.False(result.RejectedByFloor);
    }

    [Fact]
    public void ADailyRateIsConvertedAtEightHoursADay()
    {
        // 760 PLN a day is 95 PLN an hour; 800 PLN a day is 100.
        var below = SourceCriteriaDecision.Evaluate([B2B(760m, 760m, "PLN", SalaryPeriod.Day)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);
        var equal = SourceCriteriaDecision.Evaluate([B2B(800m, 800m, "PLN", SalaryPeriod.Day)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.True(below.RejectedByFloor);
        Assert.False(equal.RejectedByFloor);
    }

    [Fact]
    public void AYearlyRateIsConvertedAtTwelveMonthsOfOneHundredSixtyHours()
    {
        // 180,000 PLN a year is 93.75 PLN an hour; 192,000 is 100.
        var below = SourceCriteriaDecision.Evaluate([B2B(180_000m, null, "PLN", SalaryPeriod.Year)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);
        var equal = SourceCriteriaDecision.Evaluate([B2B(192_000m, null, "PLN", SalaryPeriod.Year)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, B2BMeets);

        Assert.True(below.RejectedByFloor);
        Assert.False(equal.RejectedByFloor);
    }

    [Fact]
    public void OneComparableRangeAtOrAboveTheFloorKeepsTheOffer()
    {
        var result = SourceCriteriaDecision.Evaluate(
            [new SalaryRange("UoP", 10_000m, 12_000m, "PLN", SalaryPeriod.Month), B2B(120m, 140m, "PLN", SalaryPeriod.Hour)],
            B2BAndHundredPerHour,
            CriteriaCheckOutcome.Checked,
            B2BMeets);

        Assert.False(result.RejectedByFloor);
    }

    [Fact]
    public void UnclearAndLowProbabilityFailsVerdictsAreMarkedUncertainInCriteriaOrder()
    {
        const string verdicts = """[{"criterion": "c2", "verdict": "fails", "probability": 0.4}, {"criterion": "c1", "verdict": "unclear", "probability": 0.5}]""";

        var result = SourceCriteriaDecision.Evaluate([B2B(150m, 150m, "PLN", SalaryPeriod.Hour)], B2BAndRemoteAndFloor, CriteriaCheckOutcome.Checked, verdicts);

        Assert.False(result.RejectedByFloor);
        Assert.Equal(["uncertain: B2B", "uncertain: fully remote"], result.Marks);
    }

    [Fact]
    public void AnUnclearB2BVerdictIsMarkedUncertainB2B()
    {
        const string verdicts = """[{"criterion": "c1", "verdict": "unclear", "probability": 0.5}]""";

        var result = SourceCriteriaDecision.Evaluate([B2B(150m, 150m, "PLN", SalaryPeriod.Hour)], B2BAndHundredPerHour, CriteriaCheckOutcome.Checked, verdicts);

        Assert.Equal(["uncertain: B2B"], result.Marks);
    }

    [Fact]
    public void ANotCheckedCheckIsMarkedNotChecked()
    {
        var result = SourceCriteriaDecision.Evaluate([B2B(150m, 150m, "PLN", SalaryPeriod.Hour)], B2BAndHundredPerHour, CriteriaCheckOutcome.NotChecked, null);

        Assert.False(result.RejectedByFloor);
        Assert.Equal(["not checked"], result.Marks);
    }

    [Fact]
    public void AMissingCheckIsMarkedNotCheckedAndTheFloorStillApplies()
    {
        var kept = SourceCriteriaDecision.Evaluate([B2B(150m, 150m, "PLN", SalaryPeriod.Hour)], B2BAndHundredPerHour, null, null);
        var rejected = SourceCriteriaDecision.Evaluate([B2B(12_000m, 12_000m, "PLN", SalaryPeriod.Month)], B2BAndHundredPerHour, null, null);

        Assert.Equal(["not checked"], kept.Marks);
        Assert.True(rejected.RejectedByFloor);
    }

    [Fact]
    public void ASourceWithoutCriteriaMakesNoDecision()
    {
        var none = SourceCriteriaDecision.Evaluate([B2B(12_000m, 12_000m, "PLN", SalaryPeriod.Month)], null, CriteriaCheckOutcome.NotChecked, null);
        var empty = SourceCriteriaDecision.Evaluate([B2B(12_000m, 12_000m, "PLN", SalaryPeriod.Month)], new SourceCriteria([]), null, null);

        Assert.False(none.RejectedByFloor);
        Assert.Empty(none.Marks);
        Assert.False(empty.RejectedByFloor);
        Assert.Empty(empty.Marks);
    }

    // ---- #247: the public salary-floor comparison the criteria-judge eval uses ----

    [Fact]
    public void CompareFloorFailsWhenEveryRangeInTheFloorsCurrencyIsBelowItAfterConversion()
    {
        var check = SourceCriteriaDecision.CompareFloor([B2B(760m, 760m, "PLN", SalaryPeriod.Day), B2B(90m, null, "PLN", SalaryPeriod.Hour)], new SalaryFloor(100m, "PLN", SalaryPeriod.Hour));

        Assert.Equal(SalaryFloorCheck.Fails, check);
    }

    [Fact]
    public void CompareFloorMeetsWhenOneRangeInTheFloorsCurrencyReachesIt()
    {
        var check = SourceCriteriaDecision.CompareFloor([B2B(90m, 95m, "PLN", SalaryPeriod.Hour), B2B(16_000m, 16_000m, "PLN", SalaryPeriod.Month)], new SalaryFloor(100m, "PLN", SalaryPeriod.Hour));

        Assert.Equal(SalaryFloorCheck.Meets, check);
    }

    [Fact]
    public void CompareFloorIsUnclearWhenNoRangeHasTheFloorsCurrency()
    {
        var check = SourceCriteriaDecision.CompareFloor([B2B(10m, 20m, "EUR", SalaryPeriod.Hour)], new SalaryFloor(100m, "PLN", SalaryPeriod.Hour));

        Assert.Equal(SalaryFloorCheck.Unclear, check);
    }

    [Fact]
    public void CompareFloorIsUnclearWithoutAnyRange()
    {
        Assert.Equal(SalaryFloorCheck.Unclear, SourceCriteriaDecision.CompareFloor([], new SalaryFloor(100m, "PLN", SalaryPeriod.Hour)));
    }
}
