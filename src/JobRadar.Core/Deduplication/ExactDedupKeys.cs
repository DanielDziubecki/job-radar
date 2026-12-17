using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Deduplication;

/// <summary>
/// The exact keys of deduplication pass 1: the normalized URL and a SHA-256 key over the normalized company, title
/// and locations. Pure functions; the keys are computed in memory and never stored.
/// </summary>
public static partial class ExactDedupKeys
{
    /// <summary>
    /// Normalizes an offer URL: trims it, lowercases the scheme and host, treats http and https as equal, drops a
    /// leading <c>www.</c>, the default port, the fragment and <c>utm_*</c> query parameters, and one trailing <c>/</c> of
    /// the path. Each <c>utm_*</c> parameter goes with one separator; every other query segment, empty ones included,
    /// is kept in its order, and a query left empty gets no <c>?</c>. User info is kept as written. A value that is not an absolute http(s) URL is only trimmed.
    /// </summary>
    public static string NormalizeUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return trimmed;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6)
        {
            // IdnHost drops the brackets; without them a port would read as part of the address.
            host = "[" + host + "]";
        }
        else if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        var builder = new StringBuilder("https://");
        if (uri.UserInfo.Length > 0)
        {
            // User info can name an account context, so offers under different user info stay apart.
            builder.Append(uri.UserInfo).Append('@');
        }

        builder.Append(host);
        if (!uri.IsDefaultPort)
        {
            builder.Append(':').Append(uri.Port.ToString(CultureInfo.InvariantCulture));
        }

        var path = uri.AbsolutePath;
        if (path.EndsWith('/'))
        {
            path = path[..^1];
        }

        builder.Append(path);
        // Uri.Query starts with the single '?' delimiter; a further '?' belongs to the first parameter.
        var query = uri.Query.StartsWith('?') ? uri.Query[1..] : uri.Query;
        // Empty segments are kept: a board can tell ?a=1&&b=2 from ?a=1&b=2, so the keys must too.
        var kept = string.Join('&', query
            .Split('&')
            .Where(p => !p.StartsWith("utm_", StringComparison.OrdinalIgnoreCase)));
        if (kept.Length > 0)
        {
            builder.Append('?').Append(kept);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The lowercase SHA-256 hex over the JSON array <c>[company, title, [locations…]]</c> of the normalized
    /// values: each trimmed, case-folded, without diacritics and with whitespace runs collapsed; the locations
    /// deduplicated and sorted ordinally. Null when the company is blank, so such an offer is grouped by URL only.
    /// </summary>
    public static string? TextKey(string? company, string title, IEnumerable<string> locations)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(locations);
        var normalizedCompany = NormalizeText(company ?? string.Empty);
        if (normalizedCompany.Length == 0)
        {
            return null;
        }

        var normalizedLocations = locations.Select(NormalizeText).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(normalizedCompany);
            writer.WriteStringValue(NormalizeText(title));
            writer.WriteStartArray();
            foreach (var location in normalizedLocations)
            {
                writer.WriteStringValue(location);
            }

            writer.WriteEndArray();
            writer.WriteEndArray();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    /// <summary>
    /// Trims, case-folds (culture-independent), removes diacritics (Kraków = Krakow, Łódź = Lodz) and collapses
    /// whitespace. Diacritics are classified per Unicode code point, so a supplementary-plane mark is stripped too.
    /// </summary>
    public static string NormalizeText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var decomposed = CaseFold(value).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            // Letters with a stroke have no decomposition, so they are mapped by hand.
            builder.Append(rune.Value switch
            {
                'ł' => "l",
                'đ' => "d",
                'ø' => "o",
                _ => rune.ToString(),
            });
        }

        var stripped = builder.ToString().Normalize(NormalizationForm.FormC);
        return Whitespace().Replace(stripped, " ").Trim();
    }

    /// <summary>
    /// Unicode Default Case Folding with full mappings (CaseFolding.txt statuses C and F), as in canonical caseless
    /// matching: the value is decomposed first so a precomposed letter folds like its parts. It folds Σ and ς to σ,
    /// ß to "ss" and the ligature ﬃ to "ffi". The table is pinned in the assembly, so a runtime upgrade can't
    /// change the keys.
    /// </summary>
    private static string CaseFold(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
        {
            if (FullCaseFolding.TryGetValue(rune.Value, out var folded))
            {
                builder.Append(folded);
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    private static readonly Dictionary<int, string> FullCaseFolding = LoadCaseFolding();

    private static Dictionary<int, string> LoadCaseFolding()
    {
        using var stream = typeof(ExactDedupKeys).Assembly.GetManifestResourceStream(CaseFoldingResource)
            ?? throw new InvalidOperationException($"The embedded resource {CaseFoldingResource} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var table = new Dictionary<int, string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // "<code>; <status>; <mapping code points>;"
            var fields = line.Split(';', StringSplitOptions.TrimEntries);
            if (fields[1] is not ("C" or "F"))
            {
                continue;
            }

            var code = int.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var mapping = new StringBuilder();
            foreach (var part in fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                mapping.Append(char.ConvertFromUtf32(int.Parse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            }

            table[code] = mapping.ToString();
        }

        return table;
    }

    private const string CaseFoldingResource = "JobRadar.Core.Deduplication.CaseFolding.txt";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
