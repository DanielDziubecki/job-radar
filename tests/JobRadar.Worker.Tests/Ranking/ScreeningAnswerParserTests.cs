using JobRadar.Core.Ranking;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>Parsing and validating the screening model's verdict, without a database.</summary>
public sealed class ScreeningAnswerParserTests
{
    [Fact]
    public void ARejectAnswerParsesToTheRejectVerdict()
    {
        var result = ScreeningAnswerParser.Parse("""{"fit":"reject"}""");

        Assert.Null(result.FailureReason);
        Assert.Equal(ScreeningFit.Reject, result.Fit);
    }

    [Fact]
    public void AMaybeAnswerParsesToTheMaybeVerdict()
    {
        var result = ScreeningAnswerParser.Parse("""{"fit":"maybe"}""");

        Assert.Null(result.FailureReason);
        Assert.Equal(ScreeningFit.Maybe, result.Fit);
    }

    [Theory]
    [InlineData(null, "answer_empty")]
    [InlineData("   ", "answer_empty")]
    [InlineData("not json", "answer_not_json")]
    [InlineData("{ \"fit\": ", "answer_not_json")]
    [InlineData("[1, 2]", "answer_not_object")]
    [InlineData("{}", "fit_missing")]
    [InlineData("""{"fit":5}""", "fit_not_string")]
    [InlineData("""{"fit":"no"}""", "fit_unknown")]
    [InlineData("""{"fit":"Reject"}""", "fit_unknown")]
    public void AnInvalidAnswerGivesItsFixedCode(string? text, string code)
    {
        var result = ScreeningAnswerParser.Parse(text);

        Assert.Null(result.Fit);
        Assert.Equal(code, result.FailureReason);
    }

    // ---- #117 review: an undecodable fit value must fall through, never throw -------------------------

    [Fact]
    public void AnUndecodableFitValueGivesAFixedCodeWithoutThrowing()
    {
        // A lone surrogate escape: JsonDocument.Parse accepts it, GetString throws on it.
        var answer = "{\"fit\":\"" + "\\ud800" + "\"}";

        var result = ScreeningAnswerParser.Parse(answer);

        Assert.Null(result.Fit);
        Assert.Equal("fit_not_decodable", result.FailureReason);
    }

    [Fact]
    public void AnUndecodablePropertyNameGivesAFixedCodeWithoutThrowing()
    {
        var answer = "{\"" + "\\ud800" + "\":\"x\",\"fit\":\"maybe\"}";

        var result = ScreeningAnswerParser.Parse(answer);

        Assert.Null(result.Fit);
        Assert.Equal("answer_property_name_not_decodable", result.FailureReason);
    }

    // ---- #117 review: conflicting duplicate verdicts must fall through, never pick one ----------------

    [Theory]
    [InlineData("""{"fit":"reject","fit":"maybe"}""")]
    [InlineData("""{"fit":"maybe","fit":"reject"}""")]
    [InlineData("""{"fit":"reject","fit":"reject"}""")]
    public void DuplicateFitFieldsGiveAFixedCodeWhateverTheirValues(string answer)
    {
        var result = ScreeningAnswerParser.Parse(answer);

        Assert.Null(result.Fit);
        Assert.Equal("fit_duplicate", result.FailureReason);
    }

    // ---- #117 review: the schema forbids extra properties, so a reply carrying one must fall through ------

    [Theory]
    [InlineData("""{"fit":"reject","note":"an obvious misfit"}""")]
    [InlineData("""{"fit":"maybe","confidence":0.9}""")]
    [InlineData("""{"extra":"x","fit":"reject"}""")]
    public void AReplyWithAnExtraPropertyFallsThroughWithAFixedCode(string answer)
    {
        var result = ScreeningAnswerParser.Parse(answer);

        Assert.Null(result.Fit);
        Assert.Equal("answer_extra_property", result.FailureReason);
    }

    [Fact]
    public void AnExtraPropertyValueNeverAppearsInTheFailureReason()
    {
        var sentinel = $"sentinel-{Guid.NewGuid():N}";

        var result = ScreeningAnswerParser.Parse($"{{\"fit\":\"reject\",\"note\":\"{sentinel}\"}}");

        Assert.Null(result.Fit);
        Assert.DoesNotContain(sentinel, result.FailureReason ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFailureReasonNeverCarriesAnswerText()
    {
        var sentinel = $"sentinel-{Guid.NewGuid():N}";

        var result = ScreeningAnswerParser.Parse($"{{\"fit\":\"{sentinel}\"}}");

        Assert.Null(result.Fit);
        Assert.DoesNotContain(sentinel, result.FailureReason ?? string.Empty, StringComparison.Ordinal);
    }
}
