using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Profile;

/// <summary>The /profile hard-filter editor's rules: ProfileParser's deal-breaker rules per field, and the mapping to deal-breakers.</summary>
public sealed class HardFilterValidationTests
{
    // ---- AC3: valid lists, work modes and salary floors -------------------------------------------------------

    [Fact]
    public void ListFieldsAreSplitOnCommasTrimmedAndKeepTheirOrder()
    {
        var result = HardFilters.Validate(new HardFilterInput(
            Company: "  Zeta Fictional ,Alpha Fictional",
            Seniority: "junior, mid",
            ContractType: "UoP",
            Location: "Invented City, Other Town",
            Skill: "COBOL , Delphi"));

        var filters = Assert.IsType<HardFilters>(result.Filters);
        Assert.Equal(["Zeta Fictional", "Alpha Fictional"], filters.Company);
        Assert.Equal(["junior", "mid"], filters.Seniority);
        Assert.Equal(["UoP"], filters.ContractType);
        Assert.Equal(["Invented City", "Other Town"], filters.Location);
        Assert.Equal(["COBOL", "Delphi"], filters.Skill);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void BlankFieldsMeanNoRule()
    {
        var result = HardFilters.Validate(new HardFilterInput(Company: "   ", SalaryAmount: " ", SalaryCurrency: "", SalaryPeriod: null));

        Assert.Equal(HardFilters.None, result.Filters);
        Assert.Empty(Assert.IsType<HardFilters>(result.Filters).ToDealBreakers());
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("hybrid")]
    [InlineData("office")]
    [InlineData("on-site")]
    [InlineData("onsite")]
    [InlineData(" On-Site ")]
    [InlineData("REMOTE, Hybrid")]
    public void KnownWorkModesAreAcceptedInAnyCase(string workMode)
    {
        Assert.True(HardFilters.Validate(new HardFilterInput(WorkMode: workMode)).IsValid);
    }

    [Theory]
    [InlineData("teleport")]
    [InlineData("remote, teleport")]
    [InlineData("on site")]
    public void AnUnknownWorkModeIsRefusedWithAFixedReason(string workMode)
    {
        var result = HardFilters.Validate(new HardFilterInput(WorkMode: workMode));

        Assert.Null(result.Filters);
        Assert.Equal(HardFilterError.UnknownWorkMode, Assert.Single(result.Errors, e => e.Key == HardFilterField.WorkMode).Value);
    }

    [Fact]
    public void AValidSalaryFloorIsParsedWithTheCurrencyUpperCased()
    {
        var result = HardFilters.Validate(new HardFilterInput(SalaryAmount: "180.50", SalaryCurrency: "pln", SalaryPeriod: "hour"));

        Assert.Equal(new SalaryFloor(180.50m, "PLN", SalaryPeriod.Hour), Assert.IsType<HardFilters>(result.Filters).SalaryFloor);
    }

    [Theory]
    [InlineData("-5", "PLN", "hour", HardFilterError.SalaryAmount)]
    [InlineData("1,5", "PLN", "hour", HardFilterError.SalaryAmount)]
    [InlineData("lots", "PLN", "hour", HardFilterError.SalaryAmount)]
    [InlineData("100", "PLNX", "hour", HardFilterError.SalaryCurrency)]
    [InlineData("100", "P1N", "hour", HardFilterError.SalaryCurrency)]
    [InlineData("100", "PLN", "week", HardFilterError.SalaryPeriod)]
    [InlineData("100", "PLN", "", HardFilterError.PartialSalaryFloor)]
    [InlineData("", "PLN", "hour", HardFilterError.PartialSalaryFloor)]
    [InlineData("100", "", "", HardFilterError.PartialSalaryFloor)]
    public void AnInvalidOrPartlyFilledSalaryFloorIsRefusedOnTheFloorField(string amount, string currency, string period, HardFilterError expected)
    {
        var result = HardFilters.Validate(new HardFilterInput(SalaryAmount: amount, SalaryCurrency: currency, SalaryPeriod: period));

        Assert.Null(result.Filters);
        Assert.Equal(expected, Assert.Single(result.Errors).Value);
        Assert.Equal(HardFilterField.SalaryFloor, Assert.Single(result.Errors).Key);
    }

    [Theory]
    [InlineData(HardFilterField.Company)]
    [InlineData(HardFilterField.Seniority)]
    [InlineData(HardFilterField.ContractType)]
    [InlineData(HardFilterField.WorkMode)]
    [InlineData(HardFilterField.Location)]
    [InlineData(HardFilterField.Skill)]
    public void AnEmptyValueBetweenCommasIsRefusedOnItsField(HardFilterField field)
    {
        const string value = "remote, , hybrid";
        var input = field switch
        {
            HardFilterField.Company => new HardFilterInput(Company: value),
            HardFilterField.Seniority => new HardFilterInput(Seniority: value),
            HardFilterField.ContractType => new HardFilterInput(ContractType: value),
            HardFilterField.WorkMode => new HardFilterInput(WorkMode: value),
            HardFilterField.Location => new HardFilterInput(Location: value),
            _ => new HardFilterInput(Skill: value),
        };

        var result = HardFilters.Validate(input);

        Assert.Null(result.Filters);
        Assert.Equal(KeyValuePair.Create(field, HardFilterError.EmptyValue), Assert.Single(result.Errors));
    }

    [Fact]
    public void EachRefusedFieldGetsItsOwnReasonAndTheValidFieldsNone()
    {
        var result = HardFilters.Validate(new HardFilterInput(
            Company: "Fictional Co",
            WorkMode: "teleport",
            Skill: "COBOL,,Delphi",
            SalaryAmount: "-5",
            SalaryCurrency: "PLN",
            SalaryPeriod: "hour"));

        Assert.Equal(
            new Dictionary<HardFilterField, HardFilterError>
            {
                [HardFilterField.WorkMode] = HardFilterError.UnknownWorkMode,
                [HardFilterField.Skill] = HardFilterError.EmptyValue,
                [HardFilterField.SalaryFloor] = HardFilterError.SalaryAmount,
            },
            result.Errors);
    }

    // ---- AC2: the mapping to deal-breakers ---------------------------------------------------------------------

    [Fact]
    public void TheMappingGivesOneDealBreakerPerNonEmptyKindInTheDocumentedOrder()
    {
        var filters = Assert.IsType<HardFilters>(HardFilters.Validate(new HardFilterInput(
            Company: "Fictional Co",
            Seniority: "junior",
            ContractType: "UoP",
            WorkMode: "on-site",
            Location: "Invented City",
            Skill: "COBOL",
            SalaryAmount: "180.50",
            SalaryCurrency: "pln",
            SalaryPeriod: "hour")).Filters);

        Assert.Equal(
            [
                new DealBreaker(DealBreakerKind.Company, ["Fictional Co"], null),
                new DealBreaker(DealBreakerKind.Seniority, ["junior"], null),
                new DealBreaker(DealBreakerKind.ContractType, ["UoP"], null),
                new DealBreaker(DealBreakerKind.WorkMode, ["on-site"], null),
                new DealBreaker(DealBreakerKind.Location, ["Invented City"], null),
                new DealBreaker(DealBreakerKind.Skill, ["COBOL"], null),
                new DealBreaker(DealBreakerKind.SalaryBelow, [], new SalaryFloor(180.50m, "PLN", SalaryPeriod.Hour)),
            ],
            filters.ToDealBreakers());
    }

    [Fact]
    public void TheMappingSkipsEmptyKinds()
    {
        var filters = Assert.IsType<HardFilters>(HardFilters.Validate(new HardFilterInput(
            WorkMode: "on-site", SalaryAmount: "180.50", SalaryCurrency: "pln", SalaryPeriod: "hour")).Filters);

        Assert.Equal(
            [
                new DealBreaker(DealBreakerKind.WorkMode, ["on-site"], null),
                new DealBreaker(DealBreakerKind.SalaryBelow, [], new SalaryFloor(180.50m, "PLN", SalaryPeriod.Hour)),
            ],
            filters.ToDealBreakers());
    }

    [Fact]
    public void StoredFiltersReadBackAsTheSameFilters()
    {
        var filters = Assert.IsType<HardFilters>(HardFilters.Validate(new HardFilterInput(
            Company: "Fictional Co, Other Co", WorkMode: "on-site", SalaryAmount: "180.50", SalaryCurrency: "pln", SalaryPeriod: "hour")).Filters);

        Assert.Equal(filters, HardFilters.FromJson(filters.ToJson()));
        Assert.Equal("[]", HardFilters.None.ToJson());
    }

    [Fact]
    public void AnOnSiteWorkModeMappingRejectsAnOfficeOfferInTheHardFilter()
    {
        var filters = Assert.IsType<HardFilters>(HardFilters.Validate(new HardFilterInput(WorkMode: "on-site")).Filters);
        var office = new Offer("Synthetic Engineer", "https://example.test/offers/1", 1) { WorkMode = "office" };
        var remote = new Offer("Synthetic Engineer", "https://example.test/offers/2", 2) { WorkMode = "remote" };

        Assert.False(HardFilter.Evaluate(office, filters.ToDealBreakers()).Passed);
        Assert.True(HardFilter.Evaluate(remote, filters.ToDealBreakers()).Passed);
    }
}
