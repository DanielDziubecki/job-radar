using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Extraction;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Extraction;

/// <summary>Parsing and validating the extraction model's answer, without a database.</summary>
public sealed class ExtractionValidatorTests
{
    private const string Url = "https://example.test/offers/42";
    private const string Payload = "Made-up offer for tests. Apply at https://example.test/offers/42 today.";

    private static JsonObject ValidAnswer() => new()
    {
        ["title"] = "Senior .NET Engineer",
        ["company"] = "Example Corp",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B", "UoP"),
        ["salaryRanges"] = new JsonArray(
            new JsonObject { ["contractType"] = "B2B", ["min"] = 180, ["max"] = 220, ["currency"] = "PLN", ["period"] = "hour" },
            new JsonObject { ["contractType"] = "UoP", ["min"] = 20000, ["max"] = 26000, ["currency"] = "PLN", ["period"] = "month" },
            new JsonObject { ["contractType"] = "B2B", ["min"] = 5000, ["max"] = null, ["currency"] = "EUR", ["period"] = "month" }),
        ["workMode"] = "hybrid",
        ["locations"] = new JsonArray("Warsaw", "Kraków"),
        ["requiredSkills"] = new JsonArray("C#", ".NET"),
        ["niceToHaveSkills"] = new JsonArray("Python"),
        ["postedDate"] = "2026-12-01",
        ["url"] = Url,
    };

    [Fact]
    public void AValidAnswerMapsEveryFieldAndEverySalaryRangeInOrder()
    {
        var result = ExtractedOfferParser.Parse(ValidAnswer().ToJsonString(), Payload);

        Assert.Null(result.FailureReason);
        var offer = Assert.IsType<ExtractedOffer>(result.Offer).ToOffer(rawOfferId: 7);
        Assert.Equal(7, offer.RawOfferId);
        Assert.Equal("Senior .NET Engineer", offer.Title);
        Assert.Equal(Url, offer.Url);
        Assert.Equal("Example Corp", offer.Company);
        Assert.Equal("senior", offer.Seniority);
        Assert.Equal(["B2B", "UoP"], offer.ContractTypes);
        Assert.Equal("hybrid", offer.WorkMode);
        Assert.Equal(["Warsaw", "Kraków"], offer.Locations);
        Assert.Equal(["C#", ".NET"], offer.RequiredSkills);
        Assert.Equal(["Python"], offer.NiceToHaveSkills);
        Assert.Equal(new DateOnly(2026, 12, 1), offer.PostedDate);
        Assert.Collection(
            offer.SalaryRanges,
            r => Assert.Equal(("B2B", 180m, (decimal?)220m, "PLN", SalaryPeriod.Hour), (r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal(("UoP", 20000m, (decimal?)26000m, "PLN", SalaryPeriod.Month), (r.ContractType, r.Min, r.Max, r.Currency, r.Period)),
            r => Assert.Equal(("B2B", 5000m, (decimal?)null, "EUR", SalaryPeriod.Month), (r.ContractType, r.Min, r.Max, r.Currency, r.Period)));
    }

    [Fact]
    public void NullOptionalFieldsAndEmptyListsAreKeptAsNullAndEmpty()
    {
        var answer = new JsonObject
        {
            ["title"] = "Engineer",
            ["company"] = null,
            ["seniority"] = null,
            ["contractTypes"] = new JsonArray(),
            ["salaryRanges"] = new JsonArray(),
            ["workMode"] = null,
            ["locations"] = new JsonArray(),
            ["requiredSkills"] = new JsonArray(),
            ["niceToHaveSkills"] = new JsonArray(),
            ["postedDate"] = null,
            ["url"] = Url,
        };

        var result = ExtractedOfferParser.Parse(answer.ToJsonString(), Payload);

        var offer = Assert.IsType<ExtractedOffer>(result.Offer).ToOffer(rawOfferId: 1);
        Assert.Null(offer.Company);
        Assert.Null(offer.Seniority);
        Assert.Null(offer.WorkMode);
        Assert.Null(offer.PostedDate);
        Assert.Empty(offer.ContractTypes);
        Assert.Empty(offer.SalaryRanges);
        Assert.Empty(offer.Locations);
        Assert.Empty(offer.RequiredSkills);
        Assert.Empty(offer.NiceToHaveSkills);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("[1, 2]")]
    [InlineData("{\"title\": ")]
    public void AnAnswerThatIsNotAJsonObjectIsRejectedWithAReason(string answer)
    {
        var result = ExtractedOfferParser.Parse(answer, Payload);

        Assert.Null(result.Offer);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    public static TheoryData<string> InvalidCases => new(ExtractionRuleCases.Names);

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void AnAnswerBreakingOneRuleIsRejectedWithAReasonAndNoException(string rule)
    {
        var answer = ValidAnswer();
        ExtractionRuleCases.Break(answer, rule);

        var result = ExtractedOfferParser.Parse(ExtractionRuleCases.ToAnswerJson(answer), Payload);

        Assert.Null(result.Offer);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Theory]
    [InlineData("{\"title\": \"Engineer\", \"\\uD800\": 1}")]
    [InlineData("{\"\\u0074itl\\uDC00\": 1}")]
    [InlineData("{\"salaryRanges\": [{\"min\": 1, \"x\\uD800\": 2}]}")]
    public void AnAnswerWithAnUndecodablePropertyNameIsRejectedWithAFixedReason(string answer)
    {
        var result = ExtractedOfferParser.Parse(answer, Payload);

        Assert.Null(result.Offer);
        Assert.Equal("answer_property_name_not_decodable", result.FailureReason);
    }

    [Fact]
    public void AContractTypeIsStoredTrimmed()
    {
        var answer = ValidAnswer();
        FirstRange(answer)["contractType"] = "  B2B  ";

        var result = ExtractedOfferParser.Parse(answer.ToJsonString(), Payload);

        Assert.Equal("B2B", Assert.IsType<ExtractedOffer>(result.Offer).ToOffer(1).SalaryRanges[0].ContractType);
    }

    [Fact]
    public void AContractTypeOfFiftyCharactersIsAccepted()
    {
        var answer = ValidAnswer();
        FirstRange(answer)["contractType"] = new string('c', 50);

        Assert.NotNull(ExtractedOfferParser.Parse(answer.ToJsonString(), Payload).Offer);
    }

    [Fact]
    public void AnEqualMinAndMaxIsAccepted()
    {
        var answer = ValidAnswer();
        FirstRange(answer)["max"] = 180;

        Assert.NotNull(ExtractedOfferParser.Parse(answer.ToJsonString(), Payload).Offer);
    }

    private static JsonObject FirstRange(JsonObject answer) =>
        Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(answer["salaryRanges"])[0]);
}
