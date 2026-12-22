using JobRadar.Core.Criteria;

namespace JobRadar.Worker.Tests.Criteria;

/// <summary>The shared drop rule: a 'fails' at or above the threshold drops an offer, nothing else does.</summary>
public sealed class CriteriaDropRuleTests
{
    private static CriterionVerdict Verdict(string id, CriterionAnswer answer, double probability) => new(
        id,
        CriterionVerdictStatus.Answered,
        answer,
        answer switch
        {
            CriterionAnswer.Meets => new CriterionProbabilities(probability, 1 - probability, 0),
            CriterionAnswer.Fails => new CriterionProbabilities(1 - probability, probability, 0),
            _ => new CriterionProbabilities(0, 1 - probability, probability),
        });

    [Fact]
    public void AFailsAtExactlyTheThresholdIsADrop()
    {
        Assert.True(CriteriaDropRule.IsDrop([Verdict("c1", CriterionAnswer.Fails, 0.9)], 0.9));
    }

    [Fact]
    public void AFailsBelowTheThresholdWithUnclearAndMeetsIsNotADrop()
    {
        var verdicts = new[]
        {
            Verdict("c1", CriterionAnswer.Fails, 0.89),
            Verdict("c2", CriterionAnswer.Unclear, 0.99),
            Verdict("c3", CriterionAnswer.Meets, 1.0),
        };

        Assert.False(CriteriaDropRule.IsDrop(verdicts, 0.9));
    }

    [Fact]
    public void AnEmptyVerdictListIsNotADrop()
    {
        Assert.False(CriteriaDropRule.IsDrop([], 0.9));
    }

    [Fact]
    public void ARefusedCriterionIsNotADrop()
    {
        Assert.False(CriteriaDropRule.IsDrop([new CriterionVerdict("c1", CriterionVerdictStatus.Refused, null, null)], 0.1));
    }
}
