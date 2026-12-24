using System.Text.Json.Nodes;
using JobRadar.Core.Extraction;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Extraction;

/// <summary>Known contract names become B2B and UoP when the parser validates the extraction answer.</summary>
public sealed class ContractNamesTests
{
    private const string Url = "https://example.test/offers/77";
    private const string Payload = "Made-up offer for tests. Apply at https://example.test/offers/77 today.";

    private static JsonObject AnswerWith(string[] contractTypes, params JsonObject[] ranges) => new()
    {
        ["title"] = "Senior .NET Engineer",
        ["company"] = "Example Corp",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray(contractTypes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
        ["salaryRanges"] = new JsonArray(ranges.Cast<JsonNode?>().ToArray()),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray(),
        ["requiredSkills"] = new JsonArray("C#"),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = Url,
    };

    private static JsonObject Range(string contractType, decimal min = 100, decimal? max = 200, string currency = "PLN", string period = "hour") => new()
    {
        ["contractType"] = contractType,
        ["min"] = min,
        ["max"] = max,
        ["currency"] = currency,
        ["period"] = period,
    };

    private static ExtractedOffer Parse(JsonObject answer)
    {
        var result = ExtractedOfferParser.Parse(answer.ToJsonString(), Payload);
        Assert.Null(result.FailureReason);
        return Assert.IsType<ExtractedOffer>(result.Offer);
    }

    [Theory]
    [InlineData("kontrakt B2B")]
    [InlineData("B2B contract")]
    [InlineData("b2b")]
    [InlineData("  Kontrakt   b2b ")]
    public void AKnownB2BNameBecomesB2BInContractTypesAndInItsSalaryRange(string name)
    {
        var offer = Parse(AnswerWith([name], Range(name)));

        Assert.Equal(["B2B"], offer.ContractTypes);
        Assert.Equal("B2B", Assert.Single(offer.SalaryRanges).ContractType);
    }

    [Theory]
    [InlineData("umowa o pracę")]
    [InlineData("Umowa o prace")]
    [InlineData("UoP")]
    [InlineData("uop")]
    [InlineData("UOP")]
    [InlineData("employment contract")]
    [InlineData("Contract of Employment")]
    public void AKnownEmploymentContractNameBecomesUoPInContractTypesAndInItsSalaryRange(string name)
    {
        var offer = Parse(AnswerWith([name], Range(name, 20000, 26000, "PLN", "month")));

        Assert.Equal(["UoP"], offer.ContractTypes);
        Assert.Equal("UoP", Assert.Single(offer.SalaryRanges).ContractType);
    }

    [Fact]
    public void AnUnknownContractNameStaysAsWritten()
    {
        var offer = Parse(AnswerWith(["UZ"], Range("umowa zlecenie")));

        Assert.Equal(["UZ"], offer.ContractTypes);
        Assert.Equal("umowa zlecenie", Assert.Single(offer.SalaryRanges).ContractType);
    }

    [Fact]
    public void PermanentBecomesUoPWhenContractTypesAlsoNameUmowaOPrace()
    {
        var offer = Parse(AnswerWith(["Permanent", "umowa o pracę"]));

        Assert.Equal(["UoP"], offer.ContractTypes);
    }

    [Fact]
    public void APermanentSalaryRangeBecomesUoPWhenAnotherRangeNamesUoP()
    {
        var offer = Parse(AnswerWith(["B2B"], Range("Permanent", 20000, 26000, "PLN", "month"), Range("UoP", 21000, 27000, "PLN", "month")));

        Assert.Equal(["UoP", "UoP"], offer.SalaryRanges.Select(r => r.ContractType));
    }

    [Fact]
    public void PermanentStaysAsWrittenWhenTheOfferNamesNoEmploymentContract()
    {
        var offer = Parse(AnswerWith(["Permanent", "B2B"], Range("Permanent", 20000, 26000, "PLN", "month")));

        Assert.Equal(["Permanent", "B2B"], offer.ContractTypes);
        Assert.Equal("Permanent", Assert.Single(offer.SalaryRanges).ContractType);
    }

    [Fact]
    public void DuplicateNamesAfterMappingKeepOneEntryAtTheirFirstPlace()
    {
        var offer = Parse(AnswerWith(["kontrakt B2B", "UoP", "B2B", "umowa o pracę"]));

        Assert.Equal(["B2B", "UoP"], offer.ContractTypes);
    }

    [Fact]
    public void TwoB2BSalaryRangesBothStayInOrderWithTheirOwnAmounts()
    {
        var offer = Parse(AnswerWith(
            ["kontrakt B2B"],
            Range("kontrakt B2B", 180, 220, "PLN", "hour"),
            Range("B2B contract", 5000, null, "EUR", "month")));

        Assert.Collection(
            offer.SalaryRanges,
            r => Assert.Equal(("B2B", 180m, (decimal?)220m, "PLN", SalaryPeriod.Hour), (r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal(("B2B", 5000m, (decimal?)null, "EUR", SalaryPeriod.Month), (r.ContractType, r.Min, r.Max, r.Currency, r.Period)));
    }
}
