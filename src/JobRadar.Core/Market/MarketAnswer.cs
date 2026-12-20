namespace JobRadar.Core.Market;

/// <summary>Whether a market answer rests on the archive or the archive holds too little to answer.</summary>
public enum MarketAnswerStatus
{
    /// <summary>The answer rests on offers or SQL results from the archive.</summary>
    Answered,

    /// <summary>The archive holds too little to answer; no answer is given rather than a guess.</summary>
    NotEnoughData,
}

/// <summary>One source an answer rests on: the offer's URL and its title. The page links only absolute http(s) URLs.</summary>
public sealed record MarketCitation(string Url, string Title);

/// <summary>
/// One SQL-computed result an answer shows: a title, the column names and the rows of string cells. A display-only
/// table; the numbers are computed by the SQL tools (#128), never estimated.
/// </summary>
public sealed record MarketSqlResult(string Title, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>What the question service answers: the status, the answer text, its citations and its SQL result tables.</summary>
public sealed record MarketAnswer(
    MarketAnswerStatus Status,
    string Text,
    IReadOnlyList<MarketCitation> Citations,
    IReadOnlyList<MarketSqlResult> SqlResults);
