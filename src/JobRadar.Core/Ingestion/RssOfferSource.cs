using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Reads offers from one RSS 2.0 or Atom feed (the root element picks the format), fetched once per run from
/// <see cref="OfferSourceSettings.Url"/>. The XML is parsed with DTDs prohibited and no resolver, so parsing makes no
/// request; a body that can't be fetched, isn't well-formed or has neither an <c>rss</c> nor an Atom <c>feed</c> root
/// fails the source. Each item/entry yields an offer whose external id is its guid/id, else its link, replaced by
/// <c>sha256:</c> + the lowercase SHA-256 hex of that text when longer than
/// <see cref="FixtureOfferSource.MaxExternalIdLength"/>; the payload is JSON with <c>externalId</c>, <c>url</c> (the
/// absolute http(s) offer URL, relative links resolved against the feed URL), <c>title</c>, <c>content</c> and
/// <c>publishedAt</c> (UTC; null when missing or unparseable). A malformed or duplicate entry is yielded as failed
/// with its 1-based ordinal (<c>entry N</c>) and a fixed reason code, never its content.
/// </summary>
public sealed class RssOfferSource : IOfferSource
{
    /// <summary>The kind used for RSS and Atom feeds.</summary>
    public const string KindName = "Rss";

    /// <summary>The entry has neither a guid/id nor a link.</summary>
    public const string MissingIdAndLinkReason = "missing_id_and_link";

    /// <summary>The entry's offer URL is missing or not an absolute http(s) URL.</summary>
    public const string InvalidOfferUrlReason = "invalid_offer_url";

    /// <summary>The entry repeats an external id already read in this run; the first entry was kept.</summary>
    public const string DuplicateIdReason = "duplicate_id";

    /// <summary>The prefix of an external id that was too long and is stored as its hash.</summary>
    public const string HashedIdPrefix = "sha256:";

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    private readonly Func<Uri, CancellationToken, Task<string>> _fetch;
    private readonly Uri _feedUrl;

    internal RssOfferSource(OfferSourceSettings settings, Func<Uri, CancellationToken, Task<string>> fetch)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _feedUrl = ParseFeedUrl(settings.Url) ?? throw new ArgumentException("RSS requires an absolute HTTP(S) feed URL.", nameof(settings));
        _fetch = fetch;
    }

    /// <inheritdoc />
    public OfferSourceSettings Settings { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var body = await _fetch(_feedUrl, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var root = Parse(body);
        var isAtom = root.Name == Atom + "feed";
        var entries = isAtom
            ? root.Elements(Atom + "entry")
            : root.Name == "rss" && root.Element("channel") is { } channel
                ? channel.Elements("item")
                : throw new XmlException("Unsupported feed format.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordinal = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ordinal++;
            var name = $"entry {ordinal.ToString(CultureInfo.InvariantCulture)}";
            var id = Text(entry.Element(isAtom ? Atom + "id" : "guid"));
            var link = isAtom ? AtomLink(entry) : Text(entry.Element("link"));
            var rawId = id ?? link;
            if (rawId is null)
            {
                yield return SourceItem.Failed(name, MissingIdAndLinkReason);
                continue;
            }

            if (ResolveOfferUrl(link) is not { } url)
            {
                yield return SourceItem.Failed(name, InvalidOfferUrlReason);
                continue;
            }

            var externalId = Bounded(rawId);
            if (!seen.Add(externalId))
            {
                yield return SourceItem.Failed(name, DuplicateIdReason);
                continue;
            }

            var title = entry.Element(isAtom ? Atom + "title" : "title")?.Value;
            var content = isAtom ? (entry.Element(Atom + "content") ?? entry.Element(Atom + "summary"))?.Value : entry.Element("description")?.Value;
            var date = isAtom ? (entry.Element(Atom + "published") ?? entry.Element(Atom + "updated"))?.Value : entry.Element("pubDate")?.Value;
            yield return Fetched(externalId, url, title, content, date);
        }
    }

    /// <summary>Whether <paramref name="url"/> is an absolute http(s) URL; returns it parsed, else null.</summary>
    internal static Uri? ParseFeedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsHttp(uri) ? uri : null;

    private static XElement Parse(string body)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var text = new StringReader(body);
        using var reader = XmlReader.Create(text, settings);
        return XDocument.Load(reader).Root ?? throw new XmlException("The feed has no root element.");
    }

    private static string? Text(XElement? element) =>
        element?.Value.Trim() is { Length: > 0 } value ? value : null;

    /// <summary>The href of the first alternate link (a link without rel is alternate).</summary>
    private static string? AtomLink(XElement entry) => entry.Elements(Atom + "link")
        .Where(link => ((string?)link.Attribute("rel"))?.Trim() is null or "alternate")
        .Select(link => ((string?)link.Attribute("href"))?.Trim())
        .FirstOrDefault(href => !string.IsNullOrEmpty(href));

    private static string Bounded(string id) => id.Length <= FixtureOfferSource.MaxExternalIdLength
        ? id
        : HashedIdPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private string? ResolveOfferUrl(string? link)
    {
        if (link is null || !Uri.TryCreate(link, UriKind.RelativeOrAbsolute, out var uri))
        {
            return null;
        }

        if (uri.IsAbsoluteUri)
        {
            return IsHttp(uri) ? link : null;
        }

        return Uri.TryCreate(_feedUrl, uri, out var resolved) && IsHttp(resolved) ? resolved.AbsoluteUri : null;
    }

    private static SourceItem Fetched(string externalId, string url, string? title, string? content, string? date)
    {
        DateTime? publishedAt = DateTimeOffset.TryParse(date?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
        var payload = JsonSerializer.Serialize(new { externalId, url, title, content, publishedAt });
        return SourceItem.Fetched(new SourceOffer(externalId, payload));
    }

    private static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
}

/// <summary>Creates RSS/Atom sources that fetch through the shared public-only fetcher, one fetcher per run.</summary>
public sealed class RssOfferSourceFactory : IOfferSourceFactory
{
    private readonly Func<OfferSourceSettings, Uri, CancellationToken, Task<string>> _fetch;

    /// <summary>Uses the shared fetcher, with the pacing and user agent of each source.</summary>
    public RssOfferSourceFactory(PublicSourceFetcherFactory fetchers)
    {
        ArgumentNullException.ThrowIfNull(fetchers);
        _fetch = async (settings, uri, cancellationToken) =>
        {
            using var fetcher = fetchers.Create(settings);
            return await fetcher.FetchAsync(uri, cancellationToken).ConfigureAwait(false);
        };
    }

    /// <summary>Fetches through <paramref name="fetch"/> instead (tests).</summary>
    internal RssOfferSourceFactory(Func<OfferSourceSettings, Uri, CancellationToken, Task<string>> fetch) => _fetch = fetch;

    /// <inheritdoc />
    public string Kind => RssOfferSource.KindName;

    /// <inheritdoc />
    public IOfferSource Create(OfferSourceSettings settings) => new RssOfferSource(settings, (uri, ct) => _fetch(settings, uri, ct));
}
