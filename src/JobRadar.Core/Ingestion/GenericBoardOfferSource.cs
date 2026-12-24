using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Reads a job board from its saved <see cref="ReadPlan"/>, with no model call: every listing page up to the plan's
/// page limit, stopping at the first page without entries, all through one <see cref="IPublicSourceFetcher"/> per source object, which <see cref="ReadPageAsync"/> shares
/// and <see cref="Dispose"/> disposes.
/// Each request carries the template's own query plus exactly the plan's search options. A <see cref="ReadMethod.Feed"/>
/// page is parsed like <see cref="RssOfferSource"/> (same payload, same failures); a <see cref="ReadMethod.JsonApi"/>
/// page yields an offer per item of the items array, with the payload <c>externalId</c>, <c>url</c> (absolute http(s),
/// relative URLs resolved against the page URL), <c>title</c> and <c>content</c>. A bad item is yielded as failed with
/// <c>entry N</c> and a fixed code. When the plan has an <see cref="ReadPlan.EmbeddedJsonSelector"/>, each page is HTML
/// parsed by the sandboxed <see cref="HtmlSelectors"/>, and the JSON is the text of the selector's first match (no match
/// throws <see cref="InvalidDataException"/>), read and paged as above; a fetch failure propagates as <see cref="SourceFetchFailedException"/>, and a page
/// that breaks the contract throws <see cref="InvalidDataException"/> with a fixed message.
/// </summary>
public sealed class GenericBoardOfferSource : IOfferSource, IOfferPageSource, IDisposable
{
    /// <summary>The item has no usable id at the plan's id path.</summary>
    public const string MissingIdReason = "missing_id";

    /// <summary>The item could not be decoded.</summary>
    public const string InvalidEntryReason = "invalid_entry";

    private readonly ReadPlan _plan;
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;
    private IPublicSourceFetcher? _fetcher;

    internal GenericBoardOfferSource(OfferSourceSettings settings, ReadPlan plan, Func<OfferSourceSettings, IPublicSourceFetcher> createFetcher)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _createFetcher = createFetcher ?? throw new ArgumentNullException(nameof(createFetcher));
    }

    /// <inheritdoc />
    public OfferSourceSettings Settings { get; }

    /// <inheritdoc />
    public bool HasDetailPart => _plan.Detail is not null;

    /// <inheritdoc />
    public Task<OfferPageResult> ReadPageAsync(SourceOffer offer, CancellationToken cancellationToken) =>
        new BoardOfferPageReader(Fetcher()).ReadAsync(_plan, offer, cancellationToken);

    /// <summary>Disposes the run's fetcher, shared by the listing and the offer pages.</summary>
    public void Dispose()
    {
        _fetcher?.Dispose();
        _fetcher = null;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var fetcher = Fetcher();
        var state = new FeedEntries.State();
        if (_plan.Method == ReadMethod.HtmlListing)
        {
            await foreach (var item in ReadHtmlListingAsync(fetcher, state, cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }

            yield break;
        }

        for (var page = 1; page <= _plan.Paging.MaxPages; page++)
        {
            var url = PageUrl(page);
            var body = await fetcher.FetchAsync(url, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var items = _plan.Method == ReadMethod.Feed
                ? FeedEntries.Read(body, url, state, cancellationToken)
                : ReadJsonPage(body, url, state, cancellationToken);
            if (items.Count == 0)
            {
                yield break;
            }

            foreach (var item in items)
            {
                yield return item;
            }
        }
    }

    // One fetcher per source object: the listing and its offer pages share its pacing (the source's RateLimit).
    private IPublicSourceFetcher Fetcher() => _fetcher ??= _createFetcher(Settings);

    /// <summary>
    /// Reads HTML listing pages: by the page token (pages 1.. up to the limit) or by following the next-page link, which
    /// stops quietly when it is missing, off the board's hosts or already fetched. A page with no item stops the reading.
    /// </summary>
    private async IAsyncEnumerable<SourceItem> ReadHtmlListingAsync(IPublicSourceFetcher fetcher, FeedEntries.State state, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var selectors = _plan.Listing!;
        var fetched = new HashSet<string>(StringComparer.Ordinal);
        Uri? url = PageUrl(1);
        for (var page = 1; url is not null && page <= _plan.Paging.MaxPages; page++)
        {
            fetched.Add(url.AbsoluteUri);
            var body = await fetcher.FetchAsync(url, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var html = HtmlSelectors.Parse(body, url);
            var matches = html.Select(selectors.ItemSelector);
            if (matches.Count == 0)
            {
                yield break;
            }

            foreach (var match in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = $"entry {(++state.Ordinal).ToString(CultureInfo.InvariantCulture)}";
                yield return ReadHtmlItem(match, name, selectors, state.Seen);
            }

            url = selectors.NextPageSelector is null ? PageUrl(page + 1) : NextPage(html, selectors.NextPageSelector, fetched);
        }
    }

    private Uri? NextPage(HtmlPage html, string selector, HashSet<string> fetched) =>
        html.SelectFirst(selector)?.ResolveLink("href") is { } next && _plan.IsOnBoardHost(next) && !fetched.Contains(next.AbsoluteUri)
            ? next
            : null;

    private SourceItem ReadHtmlItem(HtmlMatch item, string name, ListingSelectors selectors, HashSet<string> seen)
    {
        var link = item.SelectFirst(selectors.LinkSelector) ?? (item.TagName == "a" ? item : null);
        if (string.IsNullOrWhiteSpace(link?.Attribute("href")))
        {
            return SourceItem.Failed(name, RssOfferSource.MissingIdAndLinkReason);
        }

        if (link.ResolveLink("href") is not { } resolved || !_plan.IsOnBoardHost(resolved))
        {
            return SourceItem.Failed(name, RssOfferSource.InvalidOfferUrlReason);
        }

        var url = resolved.AbsoluteUri;
        var externalId = FeedEntries.Bounded(url);
        if (!seen.Add(externalId))
        {
            return SourceItem.Failed(name, RssOfferSource.DuplicateIdReason);
        }

        var title = selectors.TitleSelector is { } t ? item.SelectFirst(t)?.Text : null;
        var content = selectors.ContentSelector is { } c ? item.SelectFirst(c)?.Text : null;
        var html = item.OuterHtml;
        return SourceItem.Fetched(new SourceOffer(externalId, JsonSerializer.Serialize(new { externalId, url, title, content, html })));
    }

    private Uri PageUrl(int page)
    {
        var url = _plan.ListingUrlTemplate.Replace(ReadPlan.PageToken, _plan.Paging.ValueOf(page).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (_plan.SearchOptions.Count > 0)
        {
            var query = string.Join('&', _plan.SearchOptions.Select(o => $"{Uri.EscapeDataString(o.Parameter)}={Uri.EscapeDataString(o.Value)}"));
            url += (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + query;
        }

        return new Uri(url);
    }

    private List<SourceItem> ReadJsonPage(string body, Uri pageUrl, FeedEntries.State state, CancellationToken cancellationToken)
    {
        if (_plan.EmbeddedJsonSelector is { } selector)
        {
            body = HtmlSelectors.Parse(body, pageUrl).SelectFirst(selector)?.Text
                ?? throw new InvalidDataException("The board's page has no element at the plan's embedded JSON selector.");
        }

        using var document = Parse(body);
        var locators = _plan.Items!;
        if (Find(document.RootElement, locators.ItemsPath) is not { ValueKind: JsonValueKind.Array } array)
        {
            throw new InvalidDataException("The board's response has no items array at the plan's path.");
        }

        var items = new List<SourceItem>();
        foreach (var entry in array.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = $"entry {(++state.Ordinal).ToString(CultureInfo.InvariantCulture)}";
            try
            {
                items.Add(ReadItem(entry, name, locators, pageUrl, state.Seen));
            }
            catch (InvalidOperationException)
            {
                // A parsed JSON string may still be undecodable (e.g. a lone surrogate).
                items.Add(SourceItem.Failed(name, InvalidEntryReason));
            }
        }

        return items;
    }

    private static SourceItem ReadItem(JsonElement entry, string name, ItemLocators locators, Uri pageUrl, HashSet<string> seen)
    {
        var rawId = Find(entry, locators.IdPath) switch
        {
            { ValueKind: JsonValueKind.String } id => id.GetString(),
            { ValueKind: JsonValueKind.Number } id => id.GetRawText(),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return SourceItem.Failed(name, MissingIdReason);
        }

        var link = Find(entry, locators.UrlPath) is { ValueKind: JsonValueKind.String } u ? u.GetString()?.Trim() : null;
        if (FeedEntries.ResolveOfferUrl(link, pageUrl) is not { } url)
        {
            return SourceItem.Failed(name, RssOfferSource.InvalidOfferUrlReason);
        }

        var externalId = FeedEntries.Bounded(rawId);
        if (!seen.Add(externalId))
        {
            return SourceItem.Failed(name, RssOfferSource.DuplicateIdReason);
        }

        var title = Value(entry, locators.TitlePath);
        var content = Value(entry, locators.ContentPath);
        return SourceItem.Fetched(new SourceOffer(externalId, JsonSerializer.Serialize(new { externalId, url, title, content })));
    }

    private static JsonDocument Parse(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The board's response is not valid JSON.");
        }
    }

    /// <summary>
    /// The element at a path in the <see cref="ReadPlan"/> subset: a name step reads an object's property, an index step an
    /// array's element. Null when a step is missing, an index is past the end or a step lands on the wrong kind of value.
    /// </summary>
    internal static JsonElement? Find(JsonElement start, string path)
    {
        var current = start;
        foreach (var step in ReadPlan.PathSegments(path))
        {
            if (step.Name is { } name)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
                {
                    return null;
                }
            }
            else if (current.ValueKind == JsonValueKind.Array && step.Index < current.GetArrayLength())
            {
                current = current[step.Index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>A string field's value, any other present value's raw JSON text, or null.</summary>
    internal static string? Value(JsonElement entry, string? path) => path is null
        ? null
        : Find(entry, path) switch
        {
            null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { } value => value.GetRawText(),
        };
}

/// <summary>
/// Creates <see cref="GenericBoardOfferSource"/>s for managed <see cref="Storage.OfferSource.BoardKind"/> sources from the
/// saved plan in <see cref="OfferSourceSettings.ReadPlan"/>, with no model call. A source without a valid plan fails
/// when it is created, inside the run's per-source failure boundary.
/// </summary>
public sealed class GenericBoardOfferSourceFactory : IOfferSourceFactory
{
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;

    /// <summary>Uses the shared fetcher, one per source with its pacing and user agent.</summary>
    public GenericBoardOfferSourceFactory(PublicSourceFetcherFactory fetchers)
    {
        ArgumentNullException.ThrowIfNull(fetchers);
        _createFetcher = fetchers.Create;
    }

    /// <summary>Fetches through <paramref name="fetch"/> instead (tests).</summary>
    internal GenericBoardOfferSourceFactory(Func<OfferSourceSettings, Uri, CancellationToken, Task<string>> fetch)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        _createFetcher = settings => new DelegateFetcher((uri, ct) => fetch(settings, uri, ct));
    }

    /// <inheritdoc />
    public string Kind => Storage.OfferSource.BoardKind;

    /// <inheritdoc />
    public IOfferSource Create(OfferSourceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var plan = settings.ReadPlan is { } json
            ? ReadPlan.FromJson(json)
            : throw new InvalidOperationException("The Board source has no read plan.");
        return new GenericBoardOfferSource(settings, plan, _createFetcher);
    }

    private sealed class DelegateFetcher(Func<Uri, CancellationToken, Task<string>> fetch) : IPublicSourceFetcher
    {
        public async Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            var body = await fetch(uri, cancellationToken).ConfigureAwait(false);
            FetchedPages.Fetched();
            return body;
        }

        public void Dispose() { }
    }
}
