using JobRadar.Core.Grounding;

namespace JobRadar.Worker.Tests.Grounding;

/// <summary>#142: the aggregation and the pass gate of the grounding eval, and the judge reply parser. Pure.</summary>
public sealed class GroundingEvalTests
{
    private static readonly GroundingEvalThresholds Permissive = new() { MinTraceableShareBeforeRemoval = 0, MinMeanRelevance = 1 };

    [Fact]
    public void TheOverallSharesAreClaimWeightedAndAZeroClaimCaseAddsNothing()
    {
        var overall = GroundingEvalTotals.Overall(
        [
            new GroundingEvalCaseResult("a", 3, 2, 2, [4, 5], 0),
            new GroundingEvalCaseResult("b", 1, 1, 1, [3], 0),
            new GroundingEvalCaseResult("empty", 0, 0, 0, [], 0),
        ]);

        Assert.Equal(4, overall.Claims);
        Assert.Equal(3, overall.Kept);
        Assert.Equal(0.75, overall.TraceableBefore);
        Assert.Equal(1.0, overall.TraceableAfter);
        Assert.Equal(4.0, overall.RelevanceMean);
    }

    [Fact]
    public void AKeptClaimThatFailsRevalidationFailsTheRunWhateverTheThresholds()
    {
        var overall = GroundingEvalTotals.Overall([new GroundingEvalCaseResult("a", 2, 2, 1, [5, 5], 0)]);

        Assert.Equal(0.5, overall.TraceableAfter);
        Assert.False(overall.Passes(Permissive));
    }

    [Fact]
    public void AShareBeforeRemovalBelowItsThresholdFailsTheRun()
    {
        var overall = GroundingEvalTotals.Overall([new GroundingEvalCaseResult("a", 3, 2, 2, [4, 5], 0)]);

        Assert.False(overall.Passes(new GroundingEvalThresholds { MinTraceableShareBeforeRemoval = 0.9, MinMeanRelevance = 1 }));
        Assert.True(overall.Passes(new GroundingEvalThresholds { MinTraceableShareBeforeRemoval = 0.5, MinMeanRelevance = 1 }));
    }

    [Fact]
    public void AMeanRelevanceBelowItsThresholdFailsTheRun()
    {
        var overall = GroundingEvalTotals.Overall([new GroundingEvalCaseResult("a", 2, 2, 2, [3, 3], 0)]);

        Assert.False(overall.Passes(new GroundingEvalThresholds { MinTraceableShareBeforeRemoval = 0, MinMeanRelevance = 3.5 }));
        Assert.True(overall.Passes(new GroundingEvalThresholds { MinTraceableShareBeforeRemoval = 0, MinMeanRelevance = 3 }));
    }

    [Fact]
    public void WithNoJudgedClaimTheMeanIsNullAndTheRunFails()
    {
        var overall = GroundingEvalTotals.Overall([new GroundingEvalCaseResult("a", 2, 2, 2, [], 2)]);

        Assert.Null(overall.RelevanceMean);
        Assert.Equal(2, overall.JudgeFailed);
        Assert.False(overall.Passes(Permissive));
    }

    [Fact]
    public void WithNoClaimAtAllTheSharesAreNullAndTheRunFails()
    {
        var overall = GroundingEvalTotals.Overall([GroundingEvalCaseResult.Failed("a", "InvalidOperationException")]);

        Assert.Null(overall.TraceableBefore);
        Assert.Null(overall.TraceableAfter);
        Assert.False(overall.Passes(Permissive));
    }

    [Theory]
    [InlineData("""{"score": 4}""", 4)]
    [InlineData("""{"score":1}""", 1)]
    [InlineData("""{"score": 5}""", 5)]
    public void AJudgeReplyWithAWholeScoreFromOneToFiveIsThatScore(string reply, int expected)
    {
        Assert.Equal(expected, GroundingEval.ParseScore(reply));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("""{"score": 0}""")]
    [InlineData("""{"score": 6}""")]
    [InlineData("""{"score": 4.5}""")]
    [InlineData("""{"score": "4"}""")]
    [InlineData("""{"relevance": 4}""")]
    [InlineData("[4]")]
    public void AnyOtherJudgeReplyIsAJudgeFailure(string reply)
    {
        Assert.Null(GroundingEval.ParseScore(reply));
    }
}
