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
    /// leading <c>www.</c>, the default port, the fragment and <c>utm_*</c> query parameters (keeping the others in
    /// their order), and one trailing <c>/</c> of the path. A value that is not an absolute http(s) URL is only trimmed.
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

        var builder = new StringBuilder("https://").Append(host);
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
        var parameters = query
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("utm_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (parameters.Count > 0)
        {
            builder.Append('?').AppendJoin('&', parameters);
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

    /// <summary>Trims, case-folds (culture-independent), removes diacritics (Kraków = Krakow, Łódź = Lodz) and collapses whitespace.</summary>
    public static string NormalizeText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var decomposed = CaseFold(value).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            // Letters with a stroke have no decomposition, so they are mapped by hand.
            builder.Append(c switch
            {
                'ł' => 'l',
                'đ' => 'd',
                'ø' => 'o',
                _ => c,
            });
        }

        var stripped = builder.ToString().Normalize(NormalizationForm.FormC);
        return Whitespace().Replace(stripped, " ").Trim();
    }

    /// <summary>
    /// Culture-independent case folding. Lowercasing alone misses letters whose case forms are not a simple
    /// lower/upper pair (final sigma ς stays ς while Σ lowercases to σ), so each value goes to upper case and back
    /// to lower case, which brings every case-fold equivalent to one form. Sharp s (ß, ẞ) has no single-letter
    /// fold and is expanded to "ss", as Unicode full case folding does.
    /// </summary>
    private static string CaseFold(string value) =>
        value.ToUpperInvariant().ToLowerInvariant().Replace("ß", "ss", StringComparison.Ordinal);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
