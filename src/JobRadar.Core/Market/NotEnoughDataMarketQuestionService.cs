namespace JobRadar.Core.Market;

/// <summary>
/// The walking-skeleton question service (#125): always answers NotEnoughData with a fixed text, no citations and no
/// SQL results. The real workflow (#129) replaces this registration.
/// </summary>
public sealed class NotEnoughDataMarketQuestionService : IMarketQuestionService
{
    /// <summary>The fixed text of the not-enough-data answer.</summary>
    public const string NotEnoughDataText = "The archive doesn't hold enough offers to answer this yet, so no answer is given rather than a guess.";

    /// <inheritdoc />
    public Task<MarketAnswer> AskAsync(string question, CancellationToken cancellationToken) =>
        Task.FromResult(new MarketAnswer(MarketAnswerStatus.NotEnoughData, NotEnoughDataText, [], []));
}
