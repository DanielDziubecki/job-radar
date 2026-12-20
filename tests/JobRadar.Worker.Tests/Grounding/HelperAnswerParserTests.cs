using System.Text.Json.Nodes;
using JobRadar.Core.Grounding;

namespace JobRadar.Worker.Tests.Grounding;

/// <summary>Parsing the application helper model's answer, without a database or an LLM.</summary>
public sealed class HelperAnswerParserTests
{
    private static JsonObject ValidAnswer() => new()
    {
        ["claims"] = new JsonArray(
            new JsonObject
            {
                ["text"] = "I led the platform migration to Kubernetes.",
                ["section"] = "fit",
                ["citations"] = new JsonArray("cv-1", "cv-2"),
            },
            new JsonObject
            {
                ["text"] = "Mention the event-driven rewrite in the interview.",
                ["section"] = "talking_point",
                ["citations"] = new JsonArray("notes-7"),
            },
            new JsonObject
            {
                ["text"] = "I shipped the billing service on Azure.",
                ["section"] = "cover_letter",
                ["citations"] = new JsonArray("cv-3"),
            }),
    };

    [Fact]
    public void AValidAnswerParsesIntoClaimsInAnswerOrderWithSectionsAndCitations()
    {
        var result = HelperAnswerParser.Parse(ValidAnswer().ToJsonString());

        Assert.Null(result.FailureReason);
        Assert.NotNull(result.Answer);
        Assert.Equal(3, result.Answer.Claims.Count);

        var fit = result.Answer.Claims[0];
        Assert.Equal("I led the platform migration to Kubernetes.", fit.Text);
        Assert.Equal(ClaimSection.Fit, fit.Section);
        Assert.Equal(["cv-1", "cv-2"], fit.CitedChunkIds);

        var talkingPoint = result.Answer.Claims[1];
        Assert.Equal("Mention the event-driven rewrite in the interview.", talkingPoint.Text);
        Assert.Equal(ClaimSection.TalkingPoint, talkingPoint.Section);
        Assert.Equal(["notes-7"], talkingPoint.CitedChunkIds);

        var coverLetter = result.Answer.Claims[2];
        Assert.Equal("I shipped the billing service on Azure.", coverLetter.Text);
        Assert.Equal(ClaimSection.CoverLetter, coverLetter.Section);
        Assert.Equal(["cv-3"], coverLetter.CitedChunkIds);
    }

    [Theory]
    [InlineData(null, "answer_empty")]
    [InlineData("", "answer_empty")]
    [InlineData("   ", "answer_empty")]
    [InlineData("nope", "answer_not_json")]
    [InlineData("{ \"claims\": [", "answer_not_json")]
    [InlineData("[1, 2]", "answer_not_object")]
    [InlineData("\"just a string\"", "answer_not_object")]
    [InlineData("42", "answer_not_object")]
    public void AnAnswerThatIsNotAJsonObjectFailsWithItsCode(string? text, string code)
    {
        var result = HelperAnswerParser.Parse(text);

        Assert.Null(result.Answer);
        Assert.Equal(code, result.FailureReason);
    }

    public static TheoryData<string, string> BrokenRules => new()
    {
        { "claims missing", "claims_missing" },
        { "claims not array", "claims_not_array" },
        { "claim not object", "claim_not_object" },
        { "text missing", "claim_text_missing" },
        { "text not string", "claim_text_not_string" },
        { "text blank", "claim_text_blank" },
        { "section missing", "claim_section_missing" },
        { "section not string", "claim_section_not_string" },
        { "section unknown", "claim_section_unknown" },
        { "citations not array", "claim_citations_not_string_list" },
        { "citations item not string", "claim_citations_not_string_list" },
        { "citations item blank", "claim_citation_blank" },
    };

    [Theory]
    [MemberData(nameof(BrokenRules))]
    public void AnAnswerBreakingOneStructuralRuleFailsWithItsFixedCode(string rule, string code)
    {
        var answer = ValidAnswer();
        Break(answer, rule);

        var result = HelperAnswerParser.Parse(answer.ToJsonString());

        Assert.Null(result.Answer);
        Assert.Equal(code, result.FailureReason);
    }

    public static TheoryData<string, string> UndecodableAnswers => new()
    {
        {
            """{"claims":[{"text":"I led the Kubernetes migration.","section":"fit","citations":["cv-1"]}],"\ud800":"x"}""",
            "answer_property_name_not_decodable"
        },
        {
            """{"claims":[{"text":"I led the Kubernetes migration.","section":"fit","citations":["cv-1"],"\ud800":"x"}]}""",
            "claim_property_name_not_decodable"
        },
        {
            """{"claims":[{"text":"\ud800","section":"fit","citations":["cv-1"]}]}""",
            "claim_text_not_string"
        },
        {
            """{"claims":[{"text":"I led the Kubernetes migration.","section":"\ud800","citations":["cv-1"]}]}""",
            "claim_section_not_string"
        },
        {
            """{"claims":[{"text":"I led the Kubernetes migration.","section":"fit","citations":["\ud800"]}]}""",
            "claim_citations_not_string_list"
        },
    };

    [Theory]
    [MemberData(nameof(UndecodableAnswers))]
    public void AnAnswerWithLoneSurrogateEscapesFailsWithItsFixedCodeWithoutThrowing(string json, string code)
    {
        var result = HelperAnswerParser.Parse(json);

        Assert.Null(result.Answer);
        Assert.Equal(code, result.FailureReason);
    }

    [Fact]
    public void TheFailureReasonNeverCarriesAnswerText()
    {
        var sentinel = $"sentinel-{Guid.NewGuid():N}";
        var answer = ValidAnswer();
        var claim = FirstClaim(answer);
        claim["text"] = sentinel;
        claim["citations"] = new JsonArray(sentinel);
        claim["section"] = "unknown-section";

        var result = HelperAnswerParser.Parse(answer.ToJsonString());

        Assert.NotNull(result.FailureReason);
        Assert.DoesNotContain(sentinel, result.FailureReason, StringComparison.Ordinal);
    }

    private static JsonObject FirstClaim(JsonObject answer)
    {
        if (answer["claims"] is not JsonArray claims || claims[0] is not JsonObject claim)
        {
            throw new InvalidOperationException("The valid answer must start with a claim object.");
        }

        return claim;
    }

    private static void Break(JsonObject answer, string rule)
    {
        var claim = FirstClaim(answer);
        switch (rule)
        {
            case "claims missing": answer.Remove("claims"); break;
            case "claims not array": answer["claims"] = "cv-1"; break;
            case "claim not object": answer["claims"] = new JsonArray("not a claim"); break;
            case "text missing": claim.Remove("text"); break;
            case "text not string": claim["text"] = 5; break;
            case "text blank": claim["text"] = " \n "; break;
            case "section missing": claim.Remove("section"); break;
            case "section not string": claim["section"] = 5; break;
            case "section unknown": claim["section"] = "summary"; break;
            case "citations not array": claim["citations"] = "cv-1"; break;
            case "citations item not string": claim["citations"] = new JsonArray("cv-1", 3); break;
            case "citations item blank": claim["citations"] = new JsonArray("cv-1", "  "); break;
            default: throw new ArgumentOutOfRangeException(nameof(rule), rule, "Unknown rule.");
        }
    }
}
