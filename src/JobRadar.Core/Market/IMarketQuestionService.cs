namespace JobRadar.Core.Market;

/// <summary>
/// Answers the owner's market questions from the offer archive (#125). The walking skeleton registers a fake that
/// always answers <see cref="MarketAnswerStatus.NotEnoughData"/>; the real workflow (#129) replaces it.
/// </summary>
public interface IMarketQuestionService
{
    /// <summary>Answers <paramref name="question"/> with citations to offers and SQL-computed results, or NotEnoughData.</summary>
    Task<MarketAnswer> AskAsync(string question, CancellationToken cancellationToken);
}
