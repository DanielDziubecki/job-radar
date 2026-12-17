using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using ParsedProfile = JobRadar.Core.Profile.Profile;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>The hard filter: a profile's deal-breakers applied to normalized offers (docs/PROFILE.md).</summary>
public sealed class HardFilterTests
{
    // The example profile's rules: 0 work-mode on-site,hybrid; 1 seniority junior,intern;
    // 2 company Gloomharrow Kelp Brokers; 3 skill COBOL; 4 salary-below 180.50 PLN/hour.
    private static readonly ParsedProfile Example = ProfileParser.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Profile", "profile.example.md")));

    private static ParsedProfile ProfileWithDealBreakers(params string[] bullets) =>
        ProfileParser.Parse(
            "## CV summary\nRestores tide clocks.\n## Must-haves\n## Deal-breakers\n"
            + string.Concat(bullets.Select(bullet => $"- {bullet}\n"))
            + "## Preferences\n");

    /// <summary>An offer that passes every rule of the example profile, unless a test changes it.</summary>
    private static Offer CompliantOffer(
        string workMode = "remote",
        string seniority = "senior",
        string company = "Acme Synthetic",
        string[]? requiredSkills = null,
        string[]? niceToHaveSkills = null,
        SalaryRange[]? salaryRanges = null) =>
        new("Synthetic Engineer", "https://example.test/offers/1", 1)
        {
            WorkMode = workMode,
            Seniority = seniority,
            Company = company,
            RequiredSkills = requiredSkills ?? ["C#"],
            NiceToHaveSkills = niceToHaveSkills ?? [],
            SalaryRanges = salaryRanges ?? [new SalaryRange("B2B", 190m, 230m, "PLN", SalaryPeriod.Hour)],
        };

    private static SalaryRange PlnHour(decimal min, decimal? max) => new("B2B", min, max, "PLN", SalaryPeriod.Hour);

    private static Offer BareOffer(string[]? contractTypes = null, string[]? locations = null, SalaryRange[]? salaryRanges = null) =>
        new("Synthetic Engineer", "https://example.test/offers/2", 2)
        {
            ContractTypes = contractTypes ?? [],
            Locations = locations ?? [],
            SalaryRanges = salaryRanges ?? [],
        };

    private static void AssertPassed(HardFilterResult result)
    {
        Assert.True(result.Passed);
        Assert.Empty(result.Rejections);
    }

    private static void AssertRejected(HardFilterResult result, params HardFilterRejection[] expected)
    {
        Assert.False(result.Passed);
        Assert.Equal(expected, result.Rejections);
    }

    // ---- AC1 ---------------------------------------------------------------------------------------------

    [Fact]
    public void ACompliantOfferPassesTheExampleProfileWithNoRejections()
    {
        var result = HardFilter.Evaluate(CompliantOffer(), Example.DealBreakers);

        AssertPassed(result);
    }

    // ---- AC2 ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("hybrid")]
    [InlineData("office")]
    public void AnExcludedWorkModeIsRejectedByTheWorkModeRule(string workMode)
    {
        var result = HardFilter.Evaluate(CompliantOffer(workMode: workMode), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.WorkMode, 0));
    }

    // ---- AC3 ---------------------------------------------------------------------------------------------

    [Fact]
    public void AnExcludedSeniorityIsRejectedByTheSeniorityRule()
    {
        var result = HardFilter.Evaluate(CompliantOffer(seniority: "junior"), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.Seniority, 1));
    }

    [Fact]
    public void AnExcludedCompanyIsRejectedRegardlessOfCase()
    {
        var result = HardFilter.Evaluate(CompliantOffer(company: "gloomharrow kelp brokers"), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.Company, 2));
    }

    [Fact]
    public void AnExcludedCompanyIsRejectedWhenTheOfferCompanyCarriesASupplementaryPlaneCombiningMark()
    {
        var result = HardFilter.Evaluate(CompliantOffer(company: "Gloomharrow\U0001E944 Kelp Brokers"), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.Company, 2));
    }

    [Fact]
    public void AnExcludedRequiredSkillIsRejectedRegardlessOfCase()
    {
        var result = HardFilter.Evaluate(CompliantOffer(requiredSkills: ["C#", "cobol"]), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.Skill, 3));
    }

    // ---- AC4 ---------------------------------------------------------------------------------------------

    [Fact]
    public void AnExcludedSkillThatIsOnlyNiceToHaveDoesNotReject()
    {
        var result = HardFilter.Evaluate(CompliantOffer(niceToHaveSkills: ["COBOL"]), Example.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void ASkillThatOnlyContainsTheExcludedSkillAsASubstringDoesNotReject()
    {
        var result = HardFilter.Evaluate(CompliantOffer(requiredSkills: ["COBOLx"]), Example.DealBreakers);

        AssertPassed(result);
    }

    // ---- AC5 ---------------------------------------------------------------------------------------------

    [Fact]
    public void AComparableRangeEntirelyBelowTheFloorIsRejected()
    {
        var result = HardFilter.Evaluate(CompliantOffer(salaryRanges: [PlnHour(150m, 170m)]), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.SalaryBelow, 4));
    }

    [Fact]
    public void AnOpenEndedRangeWhoseMinIsBelowTheFloorIsRejected()
    {
        var result = HardFilter.Evaluate(CompliantOffer(salaryRanges: [PlnHour(120m, null)]), Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.SalaryBelow, 4));
    }

    [Fact]
    public void OneComparableRangeReachingTheFloorIsEnoughToPass()
    {
        var result = HardFilter.Evaluate(
            CompliantOffer(salaryRanges: [PlnHour(150m, 170m), PlnHour(160m, 190m)]),
            Example.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AnUpperAmountEqualToTheFloorIsNotBelowIt()
    {
        var result = HardFilter.Evaluate(CompliantOffer(salaryRanges: [PlnHour(150m, 180.50m)]), Example.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AnOpenEndedRangeWhoseMinReachesTheFloorPasses()
    {
        var result = HardFilter.Evaluate(CompliantOffer(salaryRanges: [PlnHour(200m, null)]), Example.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void ANonComparableRangeDoesNotSaveABelowFloorComparableRange()
    {
        var result = HardFilter.Evaluate(
            CompliantOffer(salaryRanges:
            [
                PlnHour(150m, 170m),
                new SalaryRange("UoP", 20000m, 30000m, "PLN", SalaryPeriod.Month),
            ]),
            Example.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.SalaryBelow, 4));
    }

    // ---- AC6 ---------------------------------------------------------------------------------------------

    [Fact]
    public void AnOfferWithoutSalaryRangesPassesTheSalaryRule()
    {
        var result = HardFilter.Evaluate(CompliantOffer(salaryRanges: []), Example.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AnOfferPaidOnlyInAnotherPeriodPassesTheSalaryRule()
    {
        var result = HardFilter.Evaluate(
            CompliantOffer(salaryRanges: [new SalaryRange("UoP", 20000m, null, "PLN", SalaryPeriod.Month)]),
            Example.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AnOfferPaidOnlyInAnotherCurrencyPassesTheSalaryRule()
    {
        var result = HardFilter.Evaluate(
            CompliantOffer(salaryRanges: [new SalaryRange("B2B", 100m, null, "EUR", SalaryPeriod.Hour)]),
            Example.DealBreakers);

        AssertPassed(result);
    }

    // ---- AC7 ---------------------------------------------------------------------------------------------

    [Fact]
    public void EveryRejectingRuleIsRecordedInProfileOrder()
    {
        var result = HardFilter.Evaluate(
            CompliantOffer(workMode: "hybrid", seniority: "junior", salaryRanges: [PlnHour(100m, 120m)]),
            Example.DealBreakers);

        AssertRejected(
            result,
            new HardFilterRejection(DealBreakerKind.WorkMode, 0),
            new HardFilterRejection(DealBreakerKind.Seniority, 1),
            new HardFilterRejection(DealBreakerKind.SalaryBelow, 4));
    }

    // ---- AC8 ---------------------------------------------------------------------------------------------

    private static readonly ParsedProfile UopAndKrakow = ProfileWithDealBreakers("contract-type: UoP", "location: Kraków");

    [Fact]
    public void AnOfferWhoseOnlyContractTypeIsExcludedIsRejected()
    {
        var result = HardFilter.Evaluate(BareOffer(contractTypes: ["UoP"]), UopAndKrakow.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.ContractType, 0));
    }

    [Fact]
    public void AnOfferWithAnAcceptableContractTypeBesideAnExcludedOnePasses()
    {
        var result = HardFilter.Evaluate(BareOffer(contractTypes: ["UoP", "B2B"]), UopAndKrakow.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AContractTypeKnownOnlyFromASalaryRangeCounts()
    {
        var result = HardFilter.Evaluate(
            BareOffer(salaryRanges: [new SalaryRange("UoP", 15000m, 20000m, "PLN", SalaryPeriod.Month)]),
            UopAndKrakow.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.ContractType, 0));
    }

    [Fact]
    public void AnAcceptableContractTypeFromASalaryRangeKeepsTheOfferIn()
    {
        var result = HardFilter.Evaluate(
            BareOffer(contractTypes: ["UoP"], salaryRanges: [new SalaryRange("B2B", 150m, 200m, "PLN", SalaryPeriod.Hour)]),
            UopAndKrakow.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AnExcludedLocationMatchesWithoutDiacriticsAndCase()
    {
        var result = HardFilter.Evaluate(BareOffer(locations: ["krakow"]), UopAndKrakow.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.Location, 1));
    }

    [Fact]
    public void AnOfferWithAnAcceptableLocationBesideAnExcludedOnePasses()
    {
        var result = HardFilter.Evaluate(BareOffer(locations: ["Kraków", "Gdańsk"]), UopAndKrakow.DealBreakers);

        AssertPassed(result);
    }

    // ---- AC9 ---------------------------------------------------------------------------------------------

    private static readonly ParsedProfile UopAndB2bBullets = ProfileWithDealBreakers("contract-type: UoP", "contract-type: B2B");

    [Fact]
    public void SeparateContractTypeBulletsCombineAndEachMatchingBulletIsRecorded()
    {
        var result = HardFilter.Evaluate(BareOffer(contractTypes: ["UoP", "B2B"]), UopAndB2bBullets.DealBreakers);

        AssertRejected(
            result,
            new HardFilterRejection(DealBreakerKind.ContractType, 0),
            new HardFilterRejection(DealBreakerKind.ContractType, 1));
    }

    [Fact]
    public void OnlyTheContractTypeBulletsThatMatchAreRecorded()
    {
        var result = HardFilter.Evaluate(BareOffer(contractTypes: ["UoP"]), UopAndB2bBullets.DealBreakers);

        AssertRejected(result, new HardFilterRejection(DealBreakerKind.ContractType, 0));
    }

    [Fact]
    public void AContractTypeOutsideEverySeparateBulletKeepsTheOfferIn()
    {
        var result = HardFilter.Evaluate(BareOffer(contractTypes: ["UoP", "B2B", "UZ"]), UopAndB2bBullets.DealBreakers);

        AssertPassed(result);
    }

    // ---- AC10 --------------------------------------------------------------------------------------------

    [Fact]
    public void AnOfferWithNoDataPassesEveryListRule()
    {
        var profile = ProfileWithDealBreakers(
            "company: Gloomharrow Kelp Brokers",
            "seniority: junior",
            "contract-type: UoP",
            "work-mode: on-site, hybrid, remote",
            "location: Kraków",
            "skill: COBOL");
        var offer = BareOffer();

        var result = HardFilter.Evaluate(offer, profile.DealBreakers);

        AssertPassed(result);
    }

    [Fact]
    public void AProfileWithoutDealBreakersPassesEveryOffer()
    {
        var profile = ProfileWithDealBreakers();

        var result = HardFilter.Evaluate(CompliantOffer(workMode: "office", seniority: "junior"), profile.DealBreakers);

        AssertPassed(result);
    }
}
