using System.Globalization;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Market;

/// <summary>One claim of a market answer: its text and what it cites (retrieved offer URLs or SQL result ids like <c>sql:1</c>).</summary>
public sealed record MarketClaim(string Text, IReadOnlyList<string> Citations);

/// <summary>The claims the validator kept, in their original order, and how many it dropped.</summary>
public sealed record MarketValidationResult(IReadOnlyList<MarketClaim> Kept, int RemovedCount);

/// <summary>
/// Keeps only the market claims that are grounded (#129): each claim must cite at least one source, and every source
/// it cites must be a retrieved offer URL or a known SQL result id (<c>sql:N</c>, N counting the tables from 1). A claim
/// citing an SQL result is kept only when every number in its text appears in a cell of each SQL result it cites.
/// Numbers compare by value after dropping ',', space and no-break-space group separators, so <c>12,500</c> and
/// <c>12500.0</c> match the invariant cell <c>12500</c>; a month like <c>2026-11</c> compares as written.
/// Digits glued to a letter (<c>p75</c>, <c>ES2015</c>) are not numbers. Claims citing only URLs are not number-checked. Modelled on <see cref="Grounding.GroundingValidator"/>.
/// </summary>
public static partial class MarketCitationValidator
{
    /// <summary>The prefix of an SQL result id.</summary>
    public const string SqlIdPrefix = "sql:";

    /// <summary>The id of the SQL result at <paramref name="index"/> (from 0).</summary>
    public static string SqlId(int index) => SqlIdPrefix + (index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Validates <paramref name="claims"/> against the retrieved URLs and the SQL results.</summary>
    public static MarketValidationResult Validate(
        IReadOnlyList<MarketClaim> claims, IReadOnlyCollection<string> retrievedUrls, IReadOnlyList<MarketSqlResult> sqlResults)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(retrievedUrls);
        ArgumentNullException.ThrowIfNull(sqlResults);
        var urls = new HashSet<string>(retrievedUrls, StringComparer.Ordinal);
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (var i = 0; i < sqlResults.Count; i++)
        {
            tables[SqlId(i)] = CellNumbers(sqlResults[i]);
        }

        var kept = claims.Where(claim => IsGrounded(claim, urls, tables)).ToList();
        return new MarketValidationResult(kept, claims.Count - kept.Count);
    }

    private static bool IsGrounded(MarketClaim claim, HashSet<string> urls, Dictionary<string, HashSet<string>> tables)
    {
        if (string.IsNullOrWhiteSpace(claim.Text) || claim.Citations.Count == 0)
        {
            return false;
        }

        var claimNumbers = Numbers(claim.Text);
        foreach (var citation in claim.Citations)
        {
            if (urls.Contains(citation))
            {
                continue;
            }

            if (!tables.TryGetValue(citation.Trim(), out var cellNumbers) || !claimNumbers.All(cellNumbers.Contains))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string> CellNumbers(MarketSqlResult result) =>
        result.Rows.SelectMany(row => row).SelectMany(Numbers).ToHashSet(StringComparer.Ordinal);

    /// <summary>The numbers in <paramref name="text"/>, normalized: months as yyyy-MM, others as their invariant decimal value.</summary>
    private static List<string> Numbers(string text)
    {
        var numbers = new List<string>();
        foreach (Match match in NumberPattern().Matches(text))
        {
            if (match.Groups["month"].Success)
            {
                numbers.Add(match.Groups["month"].Value);
                continue;
            }

            var digits = match.Value.Replace(",", string.Empty, StringComparison.Ordinal)
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("\u00A0", string.Empty, StringComparison.Ordinal);
            numbers.Add(decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                ? value.ToString("0.############################", CultureInfo.InvariantCulture)
                : digits);
        }

        return numbers;
    }

    // A month (2026-11 or a date 2026-11-03), a number with ',' / space / no-break-space thousands groups, or a plain
    // number, each with an optional decimal part. Digits glued to a letter (p75, ES2015, GPT4) are part of a word.
    [GeneratedRegex(@"(?<![\p{L}\d.])(?:(?<month>\d{4}-\d{2})(?:-\d{2})?(?![\d-])|\d{1,3}(?:[,\u0020\u00A0]\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?)(?![\p{L}\d])", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();
}
