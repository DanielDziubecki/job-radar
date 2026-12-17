using System.Text.Json.Nodes;
using JobRadar.Core.Ranking;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>Parsing and validating the ranking model's answer, without a database.</summary>
public sealed class RankingAnswerParserTests
{
    private static JsonObject ValidAnswer() => new()
    {
        ["score"] = 72,
        ["reason"] = "Strong match on retrieval work; the team size fits the preferences.",
        ["gaps"] = new JsonArray("LangGraph", "Python"),
    };

    [Fact]
    public void AValidAnswerParsesIntoScoreReasonAndGapsInAnswerOrder()
    {
        var result = RankingAnswerParser.Parse(ValidAnswer().ToJsonString());

        Assert.Null(result.FailureReason);
        Assert.NotNull(result.Answer);
        Assert.Equal(72, result.Answer.Score);
        Assert.Equal("Strong match on retrieval work; the team size fits the preferences.", result.Answer.Reason);
        Assert.Equal(["LangGraph", "Python"], result.Answer.Gaps);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void TheScoreBoundsZeroAndOneHundredAreAccepted(int score)
    {
        var answer = ValidAnswer();
        answer["score"] = score;

        Assert.Equal(score, RankingAnswerParser.Parse(answer.ToJsonString()).Answer?.Score);
    }

    [Fact]
    public void AnEmptyGapsListIsAccepted()
    {
        var answer = ValidAnswer();
        answer["gaps"] = new JsonArray();

        Assert.Empty(RankingAnswerParser.Parse(answer.ToJsonString()).Answer?.Gaps ?? ["missing"]);
    }

    [Fact]
    public void TwentyGapsOfOneHundredCharactersAndAReasonOfTwelveHundredAreAccepted()
    {
        var answer = ValidAnswer();
        answer["reason"] = new string('r', 1200);
        answer["gaps"] = new JsonArray(Enumerable.Range(0, 20).Select(i => (JsonNode?)JsonValue.Create(new string((char)('a' + i), 100))).ToArray());

        Assert.NotNull(RankingAnswerParser.Parse(answer.ToJsonString()).Answer);
    }

    [Theory]
    [InlineData(null, "answer_empty")]
    [InlineData("   ", "answer_empty")]
    [InlineData("nope", "answer_not_json")]
    [InlineData("{ \"score\": 5", "answer_not_json")]
    [InlineData("[1, 2]", "answer_not_object")]
    public void AnAnswerThatIsNotAJsonObjectFailsWithItsCode(string? text, string code)
    {
        var result = RankingAnswerParser.Parse(text);

        Assert.Null(result.Answer);
        Assert.Equal(code, result.FailureReason);
    }

    public static TheoryData<string, string> BrokenRules => new()
    {
        { "score missing", "score_missing" },
        { "score -1", "score_out_of_range" },
        { "score 101", "score_out_of_range" },
        { "score 72.5", "score_not_integer" },
        { "score string", "score_not_integer" },
        { "reason missing", "reason_missing" },
        { "reason not string", "reason_not_string" },
        { "reason blank", "reason_blank" },
        { "reason blank line", "reason_not_one_paragraph" },
        { "reason blank line crlf", "reason_not_one_paragraph" },
        { "reason too long", "reason_too_long" },
        { "gaps missing", "gaps_missing" },
        { "gaps not array", "gaps_not_string_list" },
        { "gaps item not string", "gaps_not_string_list" },
        { "gaps item blank", "gap_blank" },
        { "gaps item too long", "gap_too_long" },
        { "gaps too many", "gaps_too_many" },
    };

    [Theory]
    [MemberData(nameof(BrokenRules))]
    public void AnAnswerBreakingOneRuleFailsWithItsFixedCode(string rule, string code)
    {
        var answer = ValidAnswer();
        Break(answer, rule);

        var result = RankingAnswerParser.Parse(answer.ToJsonString());

        Assert.Null(result.Answer);
        Assert.Equal(code, result.FailureReason);
    }

    [Fact]
    public void TheFailureReasonNeverCarriesAnswerText()
    {
        var sentinel = $"sentinel-{Guid.NewGuid():N}";
        var answer = ValidAnswer();
        answer["reason"] = $"{sentinel}\n\n{sentinel}";

        var result = RankingAnswerParser.Parse(answer.ToJsonString());

        Assert.DoesNotContain(sentinel, result.FailureReason ?? string.Empty, StringComparison.Ordinal);
    }

    private static void Break(JsonObject answer, string rule)
    {
        switch (rule)
        {
            case "score missing": answer.Remove("score"); break;
            case "score -1": answer["score"] = -1; break;
            case "score 101": answer["score"] = 101; break;
            case "score 72.5": answer["score"] = 72.5; break;
            case "score string": answer["score"] = "72"; break;
            case "reason missing": answer.Remove("reason"); break;
            case "reason not string": answer["reason"] = 5; break;
            case "reason blank": answer["reason"] = " \n "; break;
            case "reason blank line": answer["reason"] = "First paragraph.\n\nSecond paragraph."; break;
            case "reason blank line crlf": answer["reason"] = "First paragraph.\r\n  \r\nSecond paragraph."; break;
            case "reason too long": answer["reason"] = new string('r', 1201); break;
            case "gaps missing": answer.Remove("gaps"); break;
            case "gaps not array": answer["gaps"] = "LangGraph"; break;
            case "gaps item not string": answer["gaps"] = new JsonArray("LangGraph", 3); break;
            case "gaps item blank": answer["gaps"] = new JsonArray("LangGraph", "  "); break;
            case "gaps item too long": answer["gaps"] = new JsonArray(new string('g', 101)); break;
            case "gaps too many": answer["gaps"] = new JsonArray(Enumerable.Range(0, 21).Select(i => (JsonNode?)JsonValue.Create($"skill {i}")).ToArray()); break;
            default: throw new ArgumentOutOfRangeException(nameof(rule), rule, "Unknown rule.");
        }
    }
}
