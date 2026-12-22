using JobRadar.Core.Market;

namespace JobRadar.Worker.Tests.Market;

/// <summary>#129: the market citation validator keeps only claims citing a retrieved offer or a known SQL result whose numbers it holds.</summary>
public sealed class MarketCitationValidatorTests
{
    private const string Retrieved = "https://example.test/offers/1";
    private static readonly string[] RetrievedUrls = [Retrieved, "https://example.test/offers/2"];

    private static readonly MarketSqlResult CountTable = new("Matching offers", ["Offers"], [["12500"]]);
    private static readonly MarketSqlResult SalaryTable = new(
        "Salary percentiles", ["Contract", "Currency", "Period", "P25", "Median", "P75", "Offers"],
        [["b2b", "PLN", "Hour", "180", "240", "275.5", "7"]]);
    private static readonly MarketSqlResult TrendTable = new(
        "Skill trend", ["Month", "Offers with skill", "Offers"], [["2026-11", "4", "9"], ["2026-12", "6", "11"]]);

    [Fact]
    public void AClaimWithNoCitationIsDropped()
    {
        var result = MarketCitationValidator.Validate([new MarketClaim("Many companies hire .NET developers.", [])], RetrievedUrls, []);

        Assert.Empty(result.Kept);
        Assert.Equal(1, result.RemovedCount);
    }

    [Fact]
    public void AClaimCitingAUrlThatWasNotRetrievedIsDropped()
    {
        var claim = new MarketClaim("Acme hires in Warsaw.", ["https://fabricated.example.test/offer"]);

        var result = MarketCitationValidator.Validate([claim], RetrievedUrls, []);

        Assert.Empty(result.Kept);
    }

    [Fact]
    public void AClaimCitingAnUnknownUrlNextToARetrievedOneIsDropped()
    {
        var claim = new MarketClaim("Acme hires in Warsaw.", [Retrieved, "https://fabricated.example.test/offer"]);

        var result = MarketCitationValidator.Validate([claim], RetrievedUrls, []);

        Assert.Empty(result.Kept);
    }

    [Fact]
    public void AClaimCitingAnUnknownSqlResultIdIsDropped()
    {
        var claim = new MarketClaim("There are 12500 offers.", ["sql:2"]);

        var result = MarketCitationValidator.Validate([claim], [], [CountTable]);

        Assert.Empty(result.Kept);
    }

    [Fact]
    public void AClaimWhoseNumberIsAbsentFromItsCitedSqlResultIsDropped()
    {
        var claim = new MarketClaim("There are 9000 matching offers.", ["sql:1"]);

        var result = MarketCitationValidator.Validate([claim], [], [CountTable]);

        Assert.Empty(result.Kept);
    }

    [Theory]
    [InlineData("There are 12,500 matching offers.")]
    [InlineData("There are 12 500 matching offers.")]
    [InlineData("There are 12\u00A0500 matching offers.")]
    [InlineData("There are 12500.0 matching offers.")]
    public void ANumberWithAGroupSeparatorOrATrailingPointZeroMatchesItsInvariantCell(string text)
    {
        var claim = new MarketClaim(text, ["sql:1"]);

        var result = MarketCitationValidator.Validate([claim], [], [CountTable]);

        Assert.Equal([claim], result.Kept);
    }

    [Fact]
    public void ADecimalNumberMatchesItsInvariantCell()
    {
        var claim = new MarketClaim("The B2B p75 is 275.5 PLN per hour.", ["sql:1"]);

        var result = MarketCitationValidator.Validate([claim], [], [SalaryTable]);

        Assert.Equal([claim], result.Kept);
    }

    [Fact]
    public void ASkillTrendClaimNamingAMonthMatchesTheRenderedMonthCell()
    {
        var claim = new MarketClaim("In 2026-12, 6 of 11 offers listed the skill.", ["sql:1"]);

        var result = MarketCitationValidator.Validate([claim], [], [TrendTable]);

        Assert.Equal([claim], result.Kept);
    }

    [Fact]
    public void AClaimCitingOnlyUrlsIsNotNumberChecked()
    {
        var claim = new MarketClaim("Acme pays 300 PLN per hour on B2B.", [Retrieved]);

        var result = MarketCitationValidator.Validate([claim], RetrievedUrls, []);

        Assert.Equal([claim], result.Kept);
    }

    [Fact]
    public void ValidClaimsAreKeptInOrderAndInvalidOnesBetweenThemAreDropped()
    {
        var first = new MarketClaim("Acme hires .NET engineers.", [Retrieved]);
        var uncited = new MarketClaim("Everyone wants AI skills.", []);
        var second = new MarketClaim("There are 12500 matching offers.", ["sql:1"]);
        var wrongNumber = new MarketClaim("There are 13000 matching offers.", ["sql:1"]);

        var result = MarketCitationValidator.Validate([first, uncited, second, wrongNumber], RetrievedUrls, [CountTable]);

        Assert.Equal([first, second], result.Kept);
        Assert.Equal(2, result.RemovedCount);
    }
}
