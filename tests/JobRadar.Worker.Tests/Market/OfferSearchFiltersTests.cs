using JobRadar.Core.Market;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Market;

/// <summary>The shared offer-search filters of the market questions (#125): valid state reads back, invalid state is refused.</summary>
public sealed class OfferSearchFiltersTests
{
    // ---- AC7: valid construction reads every value back unchanged ------------------------------------------------

    [Fact]
    public void AnEmptyFilterHasNullDatesNoSalaryFloorAndEmptyLists()
    {
        var filters = new OfferSearchFilters();

        Assert.Null(filters.PostedFrom);
        Assert.Null(filters.PostedTo);
        Assert.Null(filters.SalaryFloor);
        Assert.Empty(filters.Locations);
        Assert.Empty(filters.ContractTypes);
        Assert.Empty(filters.Seniorities);
    }

    [Fact]
    public void AFilterWithDatesASalaryFloorAndListsReadsEveryValueBackUnchanged()
    {
        var from = new DateOnly(2026, 11, 1);
        var to = new DateOnly(2026, 11, 30);
        var floor = new SalaryFloor(150m, "PLN", SalaryPeriod.Hour);

        var filters = new OfferSearchFilters(
            postedFrom: from,
            postedTo: to,
            salaryFloor: floor,
            locations: ["Warsaw", "Kraków"],
            contractTypes: ["B2B", "UoP"],
            seniorities: ["senior"]);

        Assert.Equal(from, filters.PostedFrom);
        Assert.Equal(to, filters.PostedTo);
        Assert.Equal(floor, filters.SalaryFloor);
        var readBack = filters.SalaryFloor;
        Assert.NotNull(readBack);
        Assert.Equal(150m, readBack.Amount);
        Assert.Equal("PLN", readBack.Currency);
        Assert.Equal(SalaryPeriod.Hour, readBack.Period);
        Assert.Equal(["Warsaw", "Kraków"], filters.Locations);
        Assert.Equal(["B2B", "UoP"], filters.ContractTypes);
        Assert.Equal(["senior"], filters.Seniorities);
    }

    // ---- AC8: invalid state is refused at construction -------------------------------------------------------------

    [Fact]
    public void APostedFromDateAfterThePostedToDateThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new OfferSearchFilters(
            postedFrom: new DateOnly(2026, 12, 2),
            postedTo: new DateOnly(2026, 12, 1)));
    }

    [Fact]
    public void ANegativeSalaryFloorAmountThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new OfferSearchFilters(
            salaryFloor: new SalaryFloor(-1m, "PLN", SalaryPeriod.Hour)));
    }

    [Fact]
    public void ACurrencyThatIsNotThreeLettersThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new OfferSearchFilters(
            salaryFloor: new SalaryFloor(150m, "PL", SalaryPeriod.Hour)));
    }
}
