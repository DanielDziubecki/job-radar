using System.Globalization;
using System.Net;
using System.Text;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Digest;

/// <summary>
/// Renders a digest as HTML and as plain text. In HTML every dynamic value is HTML-encoded, every attribute is
/// double-quoted, and an offer URL becomes a link only when it is an absolute http(s) URL; the plain text shows
/// every value verbatim.
/// </summary>
internal static class DigestRenderer
{
    /// <summary>The line both bodies show when no offer qualifies.</summary>
    public const string EmptyMessage = "No new offers match your profile today.";

    private const string Heading = "Job Radar digest";

    public static string Html(IReadOnlyList<DigestEntry> entries)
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
                var offer = entry.Offer;
                html.Append("<li class=\"offer\">\n")
                    .Append("<h2 class=\"title\">").Append(Encode(offer.Title)).Append("</h2>\n")
                    .Append("<p class=\"company\">").Append(Encode(Company(offer))).Append("</p>\n")
                    .Append("<p class=\"salary\">").Append(Encode(Salary(offer))).Append("</p>\n")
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
                    .Append("<p class=\"reason\">").Append(Encode(entry.Reason)).Append("</p>\n")
                    .Append("<p class=\"gaps\">").Append(Encode(Gaps(entry.Gaps))).Append("</p>\n")
                    .Append("<p class=\"feedback\"><a href=\"").Append(Encode(entry.UpLink)).Append("\">👍</a> ")
                    .Append("<a href=\"").Append(Encode(entry.DownLink)).Append("\">👎</a></p>\n")
                    .Append("</li>\n");
            }

            html.Append("</ol>\n");
        }

        return html.Append("</body>\n</html>\n").ToString();
    }

    public static string Text(IReadOnlyList<DigestEntry> entries)
    {
        var text = new StringBuilder().Append(Heading).Append("\n\n");
        if (entries.Count == 0)
        {
            return text.Append(EmptyMessage).Append('\n').ToString();
        }

        foreach (var entry in entries)
        {
            var offer = entry.Offer;
            text.Append(entry.Item.Position.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(offer.Title).Append('\n')
                .Append("   ").Append(Company(offer)).Append('\n')
                .Append("   ").Append(Salary(offer)).Append('\n')
                .Append("   ").Append(offer.Url).Append('\n')
                .Append("   ").Append(entry.Reason).Append('\n')
                .Append("   ").Append(Gaps(entry.Gaps)).Append('\n')
                .Append("   👍 ").Append(entry.UpLink).Append('\n')
                .Append("   👎 ").Append(entry.DownLink).Append("\n\n");
        }

        return text.ToString();
    }

    /// <summary>The company, or <c>Company not given</c>.</summary>
    public static string Company(Offer offer) => string.IsNullOrWhiteSpace(offer.Company) ? "Company not given" : offer.Company;

    /// <summary>
    /// Each range as <c>&lt;contract&gt; &lt;min&gt;–&lt;max&gt; &lt;currency&gt;/&lt;period&gt;</c> (<c>&lt;min&gt;+</c> without a max), joined
    /// with <c>; </c>, or <c>Salary not given</c>.
    /// </summary>
    public static string Salary(Offer offer)
    {
        if (offer.SalaryRanges.Count == 0)
        {
            return "Salary not given";
        }

        return string.Join("; ", offer.SalaryRanges.OrderBy(r => r.Position).Select(r =>
        {
            var amount = r.Max is { } max ? $"{Amount(r.Min)}–{Amount(max)}" : $"{Amount(r.Min)}+";
            return $"{r.ContractType} {amount} {r.Currency}/{r.Period.ToString().ToLowerInvariant()}";
        }));
    }

    /// <summary><c>Missing: a, b</c>, or <c>Missing: nothing</c>.</summary>
    public static string Gaps(IReadOnlyList<string> gaps) => gaps.Count == 0 ? "Missing: nothing" : $"Missing: {string.Join(", ", gaps)}";

    /// <summary>The stored amount without losing a digit: up to 28 fractional digits (decimal's full scale), trailing zeros dropped.</summary>
    private static string Amount(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static bool IsHttpUrl(string url) =>
        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
