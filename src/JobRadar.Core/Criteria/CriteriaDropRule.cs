namespace JobRadar.Core.Criteria;

/// <summary>
/// The one drop rule for criteria verdicts, shared by the extraction job and the criteria-judge eval so both apply
/// the same decision. A pure function: no I/O, logging or spans.
/// </summary>
public static class CriteriaDropRule
{
    /// <summary>
    /// Whether an offer with <paramref name="verdicts"/> is dropped: true when any answered verdict is
    /// <see cref="CriterionAnswer.Fails"/> with a 'fails' probability at or above <paramref name="dropProbability"/>.
    /// Meets, unclear and refused verdicts never drop, and an empty list is not a drop.
    /// </summary>
    public static bool IsDrop(IEnumerable<CriterionVerdict> verdicts, double dropProbability) =>
        DroppingCriteria(verdicts, dropProbability).Count > 0;

    /// <summary>
    /// The ids of the criteria that drop the offer under <see cref="IsDrop"/>, in verdict order; empty when it is kept.
    /// </summary>
    public static IReadOnlyList<string> DroppingCriteria(IEnumerable<CriterionVerdict> verdicts, double dropProbability)
    {
        ArgumentNullException.ThrowIfNull(verdicts);
        return verdicts
            .Where(v => v.Status == CriterionVerdictStatus.Answered
                && v.Answer == CriterionAnswer.Fails
                && v.Probabilities is { } probabilities
                && probabilities.Fails >= dropProbability)
            .Select(v => v.CriterionId)
            .ToList();
    }
}
