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
        foreach (var item in FeedEntries.Read(body, _feedUrl, new FeedEntries.State(), cancellationToken))
        {
            yield return item;
        }
    }

    /// <summary>Whether <paramref name="url"/> is an absolute http(s) URL; returns it parsed, else null.</summary>
    internal static Uri? ParseFeedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsHttp(uri) ? uri : null;

    private static bool IsHttp(Uri uri) => FeedEntries.IsHttp(uri);
}

/// <summary>
/// The RSS 2.0 / Atom entry parsing shared by <see cref="RssOfferSource"/> and <see cref="GenericBoardOfferSource"/>:
/// one body at a time, with the caller's seen ids and running ordinal so duplicates are found across pages.
/// </summary>
internal static class FeedEntries
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    /// <summary>
    /// Parses one feed body (DTDs prohibited, no resolver) into items; relative links resolve against
    /// <paramref name="baseUri"/>. Throws <see cref="XmlException"/> when the body is not a well-formed RSS or Atom feed.
    /// </summary>
    public static List<SourceItem> Read(string body, Uri baseUri, State state, CancellationToken cancellationToken)
    {
        var root = Parse(body);
        var isAtom = root.Name == Atom + "feed";
        var entries = isAtom
            ? root.Elements(Atom + "entry")
            : root.Name == "rss" && root.Element("channel") is { } channel
                ? channel.Elements("item")
                : throw new XmlException("Unsupported feed format.");

        var items = new List<SourceItem>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = $"entry {(++state.Ordinal).ToString(CultureInfo.InvariantCulture)}";
            var id = Text(entry.Element(isAtom ? Atom + "id" : "guid"));
            var link = isAtom ? AtomLink(entry) : Text(entry.Element("link"));
            var rawId = id ?? link;
            if (rawId is null)
            {
                items.Add(SourceItem.Failed(name, RssOfferSource.MissingIdAndLinkReason));
                continue;
            }

            if (ResolveOfferUrl(link, baseUri) is not { } url)
            {
                items.Add(SourceItem.Failed(name, RssOfferSource.InvalidOfferUrlReason));
                continue;
            }

            var externalId = Bounded(rawId);
            if (!state.Seen.Add(externalId))
            {
                items.Add(SourceItem.Failed(name, RssOfferSource.DuplicateIdReason));
                continue;
            }

            var title = entry.Element(isAtom ? Atom + "title" : "title")?.Value;
            var content = isAtom ? (entry.Element(Atom + "content") ?? entry.Element(Atom + "summary"))?.Value : entry.Element("description")?.Value;
            var date = isAtom ? (entry.Element(Atom + "published") ?? entry.Element(Atom + "updated"))?.Value : entry.Element("pubDate")?.Value;
            items.Add(Fetched(externalId, url, title, content, date));
        }

        return items;
    }

    /// <summary>The ids already read and the last entry ordinal, kept by the caller across the pages of one run.</summary>
    public sealed class State
    {
        /// <summary>The external ids read so far.</summary>
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        /// <summary>The 1-based ordinal of the last entry read.</summary>
        public int Ordinal { get; set; }
    }

    /// <summary>The namespace an undeclared prefix is read in by the lenient parse; no element the reader looks for is in it.</summary>
    internal const string UndeclaredPrefixNamespace = "urn:jobradar:undeclared-prefix";

    /// <summary>
    /// Parses strictly; when that fails, once more with every undeclared namespace prefix mapped to
    /// <see cref="UndeclaredPrefixNamespace"/>. Both parses prohibit DTDs and have no resolver, so any other mistake
    /// still throws and nothing is ever fetched.
    /// </summary>
    internal static XElement Parse(string body)
    {
        try
        {
            return Parse(body, context: null);
        }
        catch (XmlException)
        {
            var names = new NameTable();
            var context = new XmlParserContext(names, new LenientNamespaceManager(names), null, XmlSpace.None);
            return Parse(body, context);
        }
    }

    private static XElement Parse(string body, XmlParserContext? context)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        if (context is not null)
        {
            settings.NameTable = context.NameTable;
        }

        using var text = new StringReader(body);
        using var reader = XmlReader.Create(text, settings, context);
        return XDocument.Load(reader).Root ?? throw new XmlException("The feed has no root element.");
    }

    /// <summary>Resolves a prefix nobody declared to <see cref="UndeclaredPrefixNamespace"/> instead of failing.</summary>
    private sealed class LenientNamespaceManager(XmlNameTable names) : XmlNamespaceManager(names)
    {
        public override string? LookupNamespace(string prefix) =>
            base.LookupNamespace(prefix) ?? (prefix.Length > 0 ? UndeclaredPrefixNamespace : null);
    }

    private static string? Text(XElement? element) =>
        element?.Value.Trim() is { Length: > 0 } value ? value : null;

    /// <summary>The href of the first alternate link (a link without rel is alternate).</summary>
    private static string? AtomLink(XElement entry) => entry.Elements(Atom + "link")
        .Where(link => ((string?)link.Attribute("rel"))?.Trim() is null or "alternate")
        .Select(link => ((string?)link.Attribute("href"))?.Trim())
        .FirstOrDefault(href => !string.IsNullOrEmpty(href));

    internal static string Bounded(string id) => id.Length <= FixtureOfferSource.MaxExternalIdLength
        ? id
        : RssOfferSource.HashedIdPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    internal static string? ResolveOfferUrl(string? link, Uri baseUri)
    {
        if (link is null || !Uri.TryCreate(link, UriKind.RelativeOrAbsolute, out var uri))
        {
            return null;
        }

        if (uri.IsAbsoluteUri)
        {
            return IsHttp(uri) ? link : null;
        }

        return Uri.TryCreate(baseUri, uri, out var resolved) && IsHttp(resolved) ? resolved.AbsoluteUri : null;
    }

    private static SourceItem Fetched(string externalId, string url, string? title, string? content, string? date)
    {
        DateTime? publishedAt = DateTimeOffset.TryParse(date?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
        var payload = JsonSerializer.Serialize(new { externalId, url, title, content, publishedAt });
        return SourceItem.Fetched(new SourceOffer(externalId, payload));
    }

    internal static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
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
