using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Ingestion;

/// <summary>How a board's listing is read.</summary>
public enum ReadMethod
{
    /// <summary>A public JSON API; items and fields are found by JSON paths.</summary>
    JsonApi,

    /// <summary>An RSS 2.0 or Atom feed, parsed like <see cref="RssOfferSource"/>.</summary>
    Feed,

    /// <summary>HTML listing pages; items and fields are found by the CSS selectors of <see cref="ListingSelectors"/>.</summary>
    HtmlListing,
}

/// <summary>What kind of locator finds an offer page's content.</summary>
public enum ContentLocatorKind
{
    /// <summary>A JSON path in the <see cref="ReadPlan"/> subset.</summary>
    JsonPath,

    /// <summary>A CSS selector (its syntax is checked when the detail part runs).</summary>
    CssSelector,
}

/// <summary>
/// The paging of a listing: page n (1-based) puts <c>Start + (n - 1) * Step</c> in place of <c>{page}</c>; at most
/// <see cref="ReadPlan.MaxPagesLimit"/> pages are read.
/// </summary>
public sealed record ReadPaging
{
    /// <summary>Creates the paging; throws <see cref="ArgumentException"/> when start &lt; 0, step &lt; 1 or maxPages is outside 1..20.</summary>
    public ReadPaging(int start, int step, int maxPages)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(step, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPages, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPages, ReadPlan.MaxPagesLimit);
        Start = start;
        Step = step;
        MaxPages = maxPages;
    }

    /// <summary>The page value of the first page.</summary>
    public int Start { get; }

    /// <summary>How much the page value grows per page.</summary>
    public int Step { get; }

    /// <summary>The most pages read in one run.</summary>
    public int MaxPages { get; }

    /// <summary>The value of page <paramref name="page"/> (1-based).</summary>
    public int ValueOf(int page) => Start + ((page - 1) * Step);
}

/// <summary>One step of a JSON path in the <see cref="ReadPlan"/> subset: a property name, or (when <see cref="Name"/> is null) an array index.</summary>
internal readonly record struct PathStep(string? Name, int Index);

/// <summary>Where a JSON API's offers and their fields are: the items path from the page root, the rest relative to one item.</summary>
public sealed record ItemLocators
{
    /// <summary>Creates the locators; throws <see cref="ArgumentException"/> when a required path is missing or a path is outside the subset.</summary>
    public ItemLocators(string itemsPath, string idPath, string urlPath, string? titlePath, string? contentPath)
    {
        ItemsPath = ReadPlan.RequirePath(itemsPath);
        IdPath = ReadPlan.RequirePath(idPath);
        UrlPath = ReadPlan.RequirePath(urlPath);
        TitlePath = titlePath is null ? null : ReadPlan.RequirePath(titlePath);
        ContentPath = contentPath is null ? null : ReadPlan.RequirePath(contentPath);
    }

    /// <summary>The path of the array of offers.</summary>
    public string ItemsPath { get; }

    /// <summary>The path of an offer's id.</summary>
    public string IdPath { get; }

    /// <summary>The path of an offer's URL.</summary>
    public string UrlPath { get; }

    /// <summary>The path of an offer's title, if any.</summary>
    public string? TitlePath { get; }

    /// <summary>The path of an offer's content, if any.</summary>
    public string? ContentPath { get; }
}

/// <summary>
/// Where an HTML listing's offers and their fields are: CSS selectors, the item from the page root, the rest within one
/// item. The link's <c>href</c> is read from the first match of <see cref="LinkSelector"/> in the item, or from the item
/// itself when it is an <c>&lt;a&gt;</c> with no match. Paging is either <see cref="NextPageSelector"/> (the next page's
/// link, followed from the page) or the listing URL template's <c>{page}</c> token (a page parameter), never both.
/// </summary>
public sealed record ListingSelectors
{
    /// <summary>Creates the selectors; throws <see cref="ArgumentException"/> when a required selector is missing or any selector is invalid CSS.</summary>
    public ListingSelectors(string itemSelector, string linkSelector, string? titleSelector, string? contentSelector, string? nextPageSelector)
    {
        HtmlSelectors.Validate(itemSelector);
        HtmlSelectors.Validate(linkSelector);
        foreach (var optional in new[] { titleSelector, contentSelector, nextPageSelector })
        {
            if (optional is not null)
            {
                HtmlSelectors.Validate(optional);
            }
        }

        ItemSelector = itemSelector;
        LinkSelector = linkSelector;
        TitleSelector = titleSelector;
        ContentSelector = contentSelector;
        NextPageSelector = nextPageSelector;
    }

    /// <summary>The selector of one offer item on a listing page.</summary>
    public string ItemSelector { get; }

    /// <summary>The selector, within an item, of the element whose <c>href</c> is the offer's link.</summary>
    public string LinkSelector { get; }

    /// <summary>The selector, within an item, of the offer's title, if any.</summary>
    public string? TitleSelector { get; }

    /// <summary>The selector, within an item, of the offer's content snippet, if any.</summary>
    public string? ContentSelector { get; }

    /// <summary>The selector of the next page's link on a listing page; null when the template's page token pages.</summary>
    public string? NextPageSelector { get; }
}

/// <summary>One of the board's search options, sent as a query parameter, tied to the criterion it serves.</summary>
public sealed record PlanSearchOption
{
    /// <summary>Creates the option; throws <see cref="ArgumentException"/> when the parameter or criterion id is blank or the value is null.</summary>
    public PlanSearchOption(string parameter, string value, string criterionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parameter);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(criterionId);
        Parameter = parameter;
        Value = value;
        CriterionId = criterionId;
    }

    /// <summary>The query parameter's name.</summary>
    public string Parameter { get; }

    /// <summary>The query parameter's value (escaped when sent).</summary>
    public string Value { get; }

    /// <summary>The id of the <see cref="SourceCriterion"/> this option serves.</summary>
    public string CriterionId { get; }
}

/// <summary>Where an offer page's content is: a JSON path or a CSS selector.</summary>
public sealed record ContentLocator
{
    /// <summary>Creates the locator; throws <see cref="ArgumentException"/> on an unknown kind, a blank value or a JSON path outside the subset.</summary>
    public ContentLocator(ContentLocatorKind kind, string value)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Unknown content locator kind.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Kind = kind;
        Value = kind == ContentLocatorKind.JsonPath ? ReadPlan.RequirePath(value) : value;
    }

    /// <summary>The kind of locator.</summary>
    public ContentLocatorKind Kind { get; }

    /// <summary>The path or selector.</summary>
    public string Value { get; }
}

/// <summary>
/// How to open an offer's own page: at most one of an item-relative JSON path to its URL or a URL template with an
/// <c>{id}</c> token, plus where the page's content is. Neither is allowed only in an <see cref="ReadMethod.HtmlListing"/>
/// plan (checked by <see cref="ReadPlan"/>): the page is then the item's own link from the listing's link selector. Run by
/// <see cref="BoardOfferPageReader"/>, which for a part without a <see cref="UrlTemplate"/> opens the listing payload's
/// <c>url</c> (the listing item's raw JSON is not kept).
/// </summary>
public sealed record DetailPart
{
    /// <summary>Creates the part; throws <see cref="ArgumentException"/> when a rule is broken.</summary>
    public DetailPart(string? urlPath, string? urlTemplate, ContentLocator content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (urlPath is not null && urlTemplate is not null)
        {
            throw new ArgumentException("A detail part has at most one of a URL path or a URL template.", nameof(urlPath));
        }

        if (urlTemplate is not null && !urlTemplate.Contains(ReadPlan.IdToken, StringComparison.Ordinal))
        {
            throw new ArgumentException("A detail URL template needs an {id} token.", nameof(urlTemplate));
        }

        UrlPath = urlPath is null ? null : ReadPlan.RequirePath(urlPath);
        UrlTemplate = urlTemplate;
        Content = content;
    }

    /// <summary>The item-relative JSON path of the offer page's URL, or null.</summary>
    public string? UrlPath { get; }

    /// <summary>The offer page's URL template with an <c>{id}</c> token, or null.</summary>
    public string? UrlTemplate { get; }

    /// <summary>Where the offer page's content is.</summary>
    public ContentLocator Content { get; }
}

/// <summary>
/// A saved way of reading one job board without a model call. Every URL in the plan is an http(s) URL without user info
/// on <see cref="BoardHost"/> or one of its subdomains. Equality is by <see cref="ToCanonicalJson"/>.
/// </summary>
public sealed partial class ReadPlan : IEquatable<ReadPlan>
{
    /// <summary>The most listing pages a plan may read.</summary>
    public const int MaxPagesLimit = 20;

    /// <summary>The page token of the listing URL template.</summary>
    public const string PageToken = "{page}";

    /// <summary>The id token of the detail URL template.</summary>
    public const string IdToken = "{id}";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    /// <summary>Creates a plan; throws <see cref="ArgumentException"/> when any rule is broken. Messages never quote a URL.</summary>
    public ReadPlan(
        ReadMethod method,
        string boardHost,
        string listingUrlTemplate,
        ReadPaging paging,
        ItemLocators? items,
        IEnumerable<PlanSearchOption> searchOptions,
        DetailPart? detail,
        ListingSelectors? listing = null,
        string? embeddedJsonSelector = null)
    {
        if (!Enum.IsDefined(method))
        {
            throw new ArgumentOutOfRangeException(nameof(method), "Unknown read method.");
        }

        ArgumentNullException.ThrowIfNull(paging);
        ArgumentNullException.ThrowIfNull(searchOptions);
        if (string.IsNullOrEmpty(boardHost) || boardHost.Any(char.IsUpper) || Uri.CheckHostName(boardHost) != UriHostNameType.Dns)
        {
            throw new ArgumentException("The board host must be a lower-case host name without scheme or port.", nameof(boardHost));
        }

        if (!IsOnBoard(listingUrlTemplate, boardHost))
        {
            throw new ArgumentException("The listing URL template is not an http(s) URL on the board's host.", nameof(listingUrlTemplate));
        }

        var hasPageToken = listingUrlTemplate.Contains(PageToken, StringComparison.Ordinal);
        if (method == ReadMethod.HtmlListing && listing is null)
        {
            throw new ArgumentException("An HTML listing plan needs listing selectors.", nameof(listing));
        }

        if (method != ReadMethod.HtmlListing && listing is not null)
        {
            throw new ArgumentException("Only an HTML listing plan has listing selectors.", nameof(listing));
        }

        if (listing?.NextPageSelector is not null && hasPageToken)
        {
            throw new ArgumentException("An HTML listing pages either by its next-page link or by a page token, not both.", nameof(listing));
        }

        if (!hasPageToken && paging.MaxPages != 1 && listing?.NextPageSelector is null)
        {
            throw new ArgumentException("A listing URL template without a page token reads exactly one page.", nameof(paging));
        }

        if (method == ReadMethod.JsonApi && items is null)
        {
            throw new ArgumentException("A JSON API plan needs item locators.", nameof(items));
        }

        if (method != ReadMethod.JsonApi && items is not null)
        {
            throw new ArgumentException("Only a JSON API plan has item locators.", nameof(items));
        }

        if (embeddedJsonSelector is not null)
        {
            if (method != ReadMethod.JsonApi)
            {
                throw new ArgumentException("Only a JSON API plan has an embedded JSON selector.", nameof(embeddedJsonSelector));
            }

            HtmlSelectors.Validate(embeddedJsonSelector);
        }

        var options = searchOptions.ToList();
        if (options.Any(o => o is null))
        {
            throw new ArgumentException("A search option is missing.", nameof(searchOptions));
        }

        if (options.Select(o => o.Parameter).Distinct(StringComparer.Ordinal).Count() != options.Count)
        {
            throw new ArgumentException("Search option parameters must be unique.", nameof(searchOptions));
        }

        if (detail is { UrlPath: null, UrlTemplate: null } && method != ReadMethod.HtmlListing)
        {
            throw new ArgumentException("Only an HTML listing plan may open the item's own link as its offer page.", nameof(detail));
        }

        if (detail?.UrlTemplate is { } template && !IsOnBoard(template, boardHost))
        {
            throw new ArgumentException("The detail URL template is not an http(s) URL on the board's host.", nameof(detail));
        }

        Method = method;
        BoardHost = boardHost;
        ListingUrlTemplate = listingUrlTemplate;
        Paging = paging;
        Items = items;
        SearchOptions = options.AsReadOnly();
        Detail = detail;
        Listing = listing;
        EmbeddedJsonSelector = embeddedJsonSelector;
    }

    /// <summary>How the listing is read.</summary>
    public ReadMethod Method { get; }

    /// <summary>The host the owner typed, lower-case; every plan URL is on it or a subdomain.</summary>
    public string BoardHost { get; }

    /// <summary>The absolute listing URL, with an optional <c>{page}</c> token.</summary>
    public string ListingUrlTemplate { get; }

    /// <summary>The listing's paging.</summary>
    public ReadPaging Paging { get; }

    /// <summary>Where a JSON API's items and fields are; null for other methods.</summary>
    public ItemLocators? Items { get; }

    /// <summary>The search options, in the order they are sent.</summary>
    public IReadOnlyList<PlanSearchOption> SearchOptions { get; }

    /// <summary>How to read an offer's own page, if the listing lacks the full content.</summary>
    public DetailPart? Detail { get; }

    /// <summary>Where an HTML listing's items and fields are; null for other methods.</summary>
    public ListingSelectors? Listing { get; }

    /// <summary>
    /// For a JSON API plan whose listing is JSON embedded in an HTML page: the CSS selector of the element (e.g. a
    /// <c>script[type="application/ld+json"]</c>) whose text is the JSON the <see cref="Items"/> apply to; null when the
    /// response body itself is the JSON. Left out of the JSON form when null.
    /// </summary>
    public string? EmbeddedJsonSelector { get; }

    /// <summary>The JSON form (the canonical form).</summary>
    public string ToJson() => ToCanonicalJson();

    /// <summary>
    /// The canonical JSON: camelCase keys in ordinal order at every level, enums as strings, no whitespace and absent
    /// optional parts left out. Search options keep their order.
    /// </summary>
    public string ToCanonicalJson()
    {
        var dto = new PlanDto(
            Method,
            BoardHost,
            ListingUrlTemplate,
            new PagingDto(Paging.Start, Paging.Step, Paging.MaxPages),
            Items is { } i ? new ItemsDto(i.ItemsPath, i.IdPath, i.UrlPath, i.TitlePath, i.ContentPath) : null,
            SearchOptions.Select(o => (OptionDto?)new OptionDto(o.Parameter, o.Value, o.CriterionId)).ToList(),
            Detail is { } d ? new DetailDto(d.UrlPath, d.UrlTemplate, new ContentDto(d.Content.Kind, d.Content.Value)) : null,
            Listing is { } l ? new ListingDto(l.ItemSelector, l.LinkSelector, l.TitleSelector, l.ContentSelector, l.NextPageSelector) : null,
            EmbeddedJsonSelector);
        var node = JsonSerializer.SerializeToNode(dto, JsonOptions);
        return Sorted(node)?.ToJsonString() ?? "null";
    }

    /// <summary>Reads the JSON form; throws <see cref="FormatException"/> with a fixed message on malformed JSON or a broken rule.</summary>
    public static ReadPlan FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            var dto = JsonSerializer.Deserialize<PlanDto>(json, JsonOptions) ?? throw new FormatException("The read plan JSON is null.");
            return new ReadPlan(
                dto.Method ?? throw new FormatException("The read plan has no method."),
                dto.BoardHost ?? string.Empty,
                dto.ListingUrlTemplate ?? string.Empty,
                dto.Paging is { } p
                    ? new ReadPaging(
                        p.Start ?? throw new FormatException("The paging has no start."),
                        p.Step ?? throw new FormatException("The paging has no step."),
                        p.MaxPages ?? throw new FormatException("The paging has no maxPages."))
                    : throw new FormatException("The read plan has no paging."),
                dto.Items is { } i ? new ItemLocators(i.ItemsPath ?? string.Empty, i.IdPath ?? string.Empty, i.UrlPath ?? string.Empty, i.TitlePath, i.ContentPath) : null,
                (dto.SearchOptions ?? throw new FormatException("The read plan has no search options."))
                    .Select(o => o is null
                        ? throw new FormatException("A search option is null.")
                        : new PlanSearchOption(o.Parameter ?? string.Empty, o.Value ?? throw new FormatException("A search option has no value."), o.CriterionId ?? string.Empty)),
                dto.Detail is { } d
                    ? new DetailPart(
                        d.UrlPath,
                        d.UrlTemplate,
                        d.Content is { } c
                            ? new ContentLocator(c.Kind ?? throw new FormatException("A content locator has no kind."), c.Value ?? string.Empty)
                            : throw new FormatException("A detail part has no content locator."))
                    : null,
                dto.Listing is { } l ? new ListingSelectors(l.ItemSelector ?? string.Empty, l.LinkSelector ?? string.Empty, l.TitleSelector, l.ContentSelector, l.NextPageSelector) : null,
                dto.EmbeddedJsonSelector);
        }
        catch (JsonException)
        {
            throw new FormatException("The read plan JSON is malformed.");
        }
        catch (ArgumentException)
        {
            throw new FormatException("The read plan JSON breaks a domain rule.");
        }
    }

    /// <inheritdoc />
    public bool Equals(ReadPlan? other) => other is not null && string.Equals(ToCanonicalJson(), other.ToCanonicalJson(), StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ReadPlan);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ToCanonicalJson());

    /// <summary>
    /// Returns <paramref name="path"/> when it is in the subset ('$' then steps, each a dot name <c>.name</c>, an array index
    /// <c>[n]</c> or a single-quoted name <c>['name']</c>, mixed freely; no wildcards, filters, slices or <c>..</c>);
    /// else throws <see cref="ArgumentException"/>.
    /// </summary>
    internal static string RequirePath(string? path) => path is not null && PathPattern().IsMatch(path)
        ? path
        : throw new ArgumentException("A JSON path is missing or outside the supported subset.", nameof(path));

    /// <summary>The steps of a path in the subset, in order (none for '$'): property names and array indexes.</summary>
    internal static IReadOnlyList<PathStep> PathSegments(string path)
    {
        var steps = new List<PathStep>();
        foreach (Match step in PathStepPattern().Matches(path))
        {
            if (step.Groups["index"].Success)
            {
                // An index too large for an int can never be inside an array: it reads as out of range.
                steps.Add(new PathStep(null, int.TryParse(step.Groups["index"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) ? index : int.MaxValue));
            }
            else
            {
                steps.Add(new PathStep(step.Groups["name"].Value, 0));
            }
        }

        return steps;
    }

    /// <summary>Whether <paramref name="uri"/> is an absolute http(s) URL without user info on the board host or a subdomain.</summary>
    internal bool IsOnBoardHost(Uri uri) => IsOnBoard(uri.IsAbsoluteUri ? uri.AbsoluteUri : null, BoardHost);

    /// <summary>Whether a URL template, with its tokens filled, is an http(s) URL without user info on the board host or a subdomain.</summary>
    private static bool IsOnBoard(string? template, string boardHost)
    {
        if (string.IsNullOrEmpty(template))
        {
            return false;
        }

        var filled = template.Replace(PageToken, "1", StringComparison.Ordinal).Replace(IdToken, "1", StringComparison.Ordinal);
        if (!Uri.TryCreate(filled, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return host == boardHost || host.EndsWith("." + boardHost, StringComparison.Ordinal);
    }

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Sorted).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    [GeneratedRegex(@"^\$(\.[A-Za-z0-9_\-]+|\[[0-9]+\]|\['[^'\\\p{Cc}]+'\])*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"\.(?<name>[A-Za-z0-9_\-]+)|\[(?<index>[0-9]+)\]|\['(?<name>[^'\\\p{Cc}]+)'\]", RegexOptions.CultureInvariant)]
    private static partial Regex PathStepPattern();

    private sealed record PlanDto(
        ReadMethod? Method,
        string? BoardHost,
        string? ListingUrlTemplate,
        PagingDto? Paging,
        ItemsDto? Items,
        List<OptionDto?>? SearchOptions,
        DetailDto? Detail,
        ListingDto? Listing,
        string? EmbeddedJsonSelector);

    private sealed record PagingDto(int? Start, int? Step, int? MaxPages);

    private sealed record ItemsDto(string? ItemsPath, string? IdPath, string? UrlPath, string? TitlePath, string? ContentPath);

    private sealed record OptionDto(string? Parameter, string? Value, string? CriterionId);

    private sealed record DetailDto(string? UrlPath, string? UrlTemplate, ContentDto? Content);

    private sealed record ListingDto(string? ItemSelector, string? LinkSelector, string? TitleSelector, string? ContentSelector, string? NextPageSelector);

    private sealed record ContentDto(ContentLocatorKind? Kind, string? Value);
}
