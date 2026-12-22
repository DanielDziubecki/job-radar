using System.Globalization;
using System.Net;
using System.Text;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Digest;

/// <summary>
/// Renders a digest as HTML and as plain text. In HTML every dynamic value is HTML-encoded, every attribute is
/// double-quoted, and an offer URL becomes a link only when it is an absolute http(s) URL; the plain text shows
/// every value verbatim. The 👍/👎 line appears only when the entries carry links. The formatting helpers are public
/// so the in-app digest pages show snapshot values exactly as the bodies do.
/// </summary>
public static class DigestRenderer
{
    /// <summary>What <see cref="Company(string?)"/> shows when the offer gives none.</summary>
    public const string CompanyNotGiven = "Company not given";

    /// <summary>What <see cref="Salary"/> shows when the offer gives none.</summary>
    public const string SalaryNotGiven = "Salary not given";

    /// <summary>The criteria mark of an offer its source's check did not judge.</summary>
    public const string NotCheckedMark = Ranking.SourceCriteriaDecision.NotChecked;

    /// <summary>The prefix of the criteria mark of a criterion that could not be settled, e.g. <c>uncertain: B2B</c>.</summary>
    public const string UncertainMarkPrefix = Ranking.SourceCriteriaDecision.UncertainPrefix;

    /// <summary>The line both bodies show when no offer qualifies.</summary>
    public const string EmptyMessage = "No new offers match your profile today.";

    private const string Heading = "Job Radar digest";

    internal static string Html(IReadOnlyList<DigestEntry> entries)
    {
        var html = new StringBuilder()
            .Append("<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n<title>").Append(Heading).Append("</title>\n</head>\n<body>\n")
            .Append("<h1>").Append(Heading).Append("</h1>\n");
        if (entries.Count == 0)
        {
            html.Append("<p>").Append(EmptyMessage).Append("</p>\n");
        }
        else
        {
            html.Append("<ol>\n");
            foreach (var entry in entries)
            {
                var offer = entry.Snapshot;
                html.Append("<li class=\"offer\">\n")
                    .Append("<h2 class=\"title\">").Append(Encode(offer.Title)).Append("</h2>\n")
                    .Append("<p class=\"company\">").Append(Encode(Company(offer.Company))).Append("</p>\n")
                    .Append("<p class=\"salary\">").Append(Encode(Salary(offer.SalaryRanges))).Append("</p>\n")
                    .Append("<p class=\"url\">");
                if (IsHttpUrl(offer.Url))
                {
                    html.Append("<a href=\"").Append(Encode(offer.Url)).Append("\">").Append(Encode(offer.Url)).Append("</a>");
                }
                else
                {
                    html.Append(Encode(offer.Url));
                }

                html.Append("</p>\n")
                    .Append("<p class=\"reason\">").Append(Encode(offer.Reason)).Append("</p>\n")
                    .Append("<p class=\"gaps\">").Append(Encode(Gaps(offer.Gaps))).Append("</p>\n");
                if (entry is { UpLink: { } up, DownLink: { } down })
                {
                    html.Append("<p class=\"feedback\"><a href=\"").Append(Encode(up)).Append("\">👍</a> ")
                        .Append("<a href=\"").Append(Encode(down)).Append("\">👎</a></p>\n");
                }

                html.Append("</li>\n");
            }

            html.Append("</ol>\n");
        }

        return html.Append("</body>\n</html>\n").ToString();
    }

    internal static string Text(IReadOnlyList<DigestEntry> entries)
    {
        var text = new StringBuilder().Append(Heading).Append("\n\n");
        if (entries.Count == 0)
        {
            return text.Append(EmptyMessage).Append('\n').ToString();
        }

        foreach (var entry in entries)
        {
            var offer = entry.Snapshot;
            text.Append(entry.Position.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(offer.Title).Append('\n')
                .Append("   ").Append(Company(offer.Company)).Append('\n')
                .Append("   ").Append(Salary(offer.SalaryRanges)).Append('\n')
                .Append("   ").Append(offer.Url).Append('\n')
                .Append("   ").Append(offer.Reason).Append('\n')
                .Append("   ").Append(Gaps(offer.Gaps)).Append('\n');
            if (entry is { UpLink: { } up, DownLink: { } down })
            {
                text.Append("   👍 ").Append(up).Append('\n')
                    .Append("   👎 ").Append(down).Append('\n');
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    /// <summary>The company, or <c>Company not given</c>.</summary>
    public static string Company(string? company) => string.IsNullOrWhiteSpace(company) ? CompanyNotGiven : company;

    /// <summary>
    /// Each range as <c>&lt;contract&gt; &lt;min&gt;–&lt;max&gt; &lt;currency&gt;/&lt;period&gt;</c> (<c>&lt;min&gt;+</c> without a max), joined
    /// with <c>; </c>, or <c>Salary not given</c>.
    /// </summary>
    public static string Salary(IReadOnlyList<DigestSalarySnapshot> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0)
        {
            return SalaryNotGiven;
        }

        return string.Join("; ", ranges.Select(r => SalaryRange(r, r.Period.ToString().ToLowerInvariant())));
    }

    /// <summary>
    /// One range as <c>&lt;contract&gt; &lt;min&gt;–&lt;max&gt; &lt;currency&gt;/&lt;period&gt;</c> with the given period word, so the
    /// pages can show it in the owner's language while amounts, currency and contract type stay as stored.
    /// </summary>
    public static string SalaryRange(DigestSalarySnapshot range, string periodWord)
    {
        ArgumentNullException.ThrowIfNull(range);
        var amount = range.Max is { } max ? $"{Amount(range.Min)}–{Amount(max)}" : $"{Amount(range.Min)}+";
        return $"{range.ContractType} {amount} {range.Currency}/{periodWord}";
    }

    /// <summary><c>Missing: a, b</c>, or <c>Missing: nothing</c>.</summary>
    public static string Gaps(IReadOnlyList<string> gaps)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        return gaps.Count == 0 ? "Missing: nothing" : $"Missing: {string.Join(", ", gaps)}";
    }

    /// <summary>The stored amount without losing a digit: up to 28 fractional digits (decimal's full scale), trailing zeros dropped.</summary>
    private static string Amount(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>True only for an absolute http or https URL: the only offer URLs that may become a link.</summary>
    public static bool IsHttpUrl(string url) =>
        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
