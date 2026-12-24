using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Why a plan's first listing page gave no offers: a fixed <see cref="Code"/> (<see cref="BoardPlanDiagnostics"/>), the
/// plan's own selector or path it is about, a count and an HTTP status. Never holds page text.
/// </summary>
public sealed record BoardPlanDiagnostic(string Code, string? Target = null, int? Count = null, int? Status = null)
{
    /// <summary>
    /// For <see cref="BoardPlanDiagnostics.DetailContentEmpty"/>: each step of the plan's selector and how many elements
    /// it matches on one sample offer page. Only the plan's own selector text and numbers.
    /// </summary>
    public IReadOnlyList<SelectorPart>? Parts { get; init; }

    /// <summary>The fixed sentence sent to the model: only the code's wording, the plan's own selector or path and numbers.</summary>
    public string Sentence()
    {
        var target = Target is null ? string.Empty : JsonSerializer.Serialize(Target);
        var count = (Count ?? 0).ToString(CultureInfo.InvariantCulture);
        return Code switch
        {
            BoardPlanDiagnostics.ItemSelectorMatchedNone => $"the item selector {target} matched 0 elements (0 items).",
            BoardPlanDiagnostics.LinkSelectorMatchedNone => $"the link selector {target} matched nothing with an href in {count} items.",
            BoardPlanDiagnostics.ItemsPathNotArray => $"the items path {target} was not found or is not an array.",
            BoardPlanDiagnostics.EmbeddedJsonMissing => $"the embedded-JSON element {target} was missing.",
            BoardPlanDiagnostics.NotJson => "the response was not JSON.",
            BoardPlanDiagnostics.NotFeed => "the response was not an RSS or Atom feed.",
            BoardPlanDiagnostics.FeedUnreadable => "the response could not be read as XML, even leniently (it is not well-formed or declares a DTD).",
            BoardPlanDiagnostics.DetailContentEmpty => DetailContentEmptySentence(target),
            BoardPlanDiagnostics.NotJobOffers => $"none of the {count} checked items looks like a job offer (no company, location, required skill or salary found); the plan reads something other than the job list.",
            BoardPlanDiagnostics.NoEntries => "the listing had 0 entries.",
            BoardPlanDiagnostics.AllEntriesFailed => $"all {count} entries failed to read (no usable id or offer link on the board's host).",
            BoardPlanDiagnostics.ListingFetchFailed => Status is { } status
                ? $"the listing fetch failed with HTTP status {status.ToString(CultureInfo.InvariantCulture)}."
                : "the listing fetch failed.",
            _ => "the listing gave no offers.",
        };
    }

    private string DetailContentEmptySentence(string target)
    {
        var parts = string.Join(", ", (Parts ?? []).Select(p =>
            $"{JsonSerializer.Serialize(p.Selector)} {p.Count.ToString(CultureInfo.InvariantCulture)} {(p.Count == 1 ? "element" : "elements")}"));
        return $"the offer pages answered, but the detail content selector {target} gave no text on any of them. "
            + $"On one sample offer page its parts match: {parts}. "
            + "An element may sit outside its visual parent in the HTML (for example on a streamed page), "
            + "so a short selector on the content itself is safer than one through its ancestors.";
    }
}

/// <summary>One step of a CSS selector (a prefix of it, as the plan wrote it) and the elements it matched.</summary>
public sealed record SelectorPart(string Selector, int Count);

/// <summary>
/// The dry read of a plan's first listing page (#410), through <see cref="GenericBoardOfferSource"/> with no offer page,
/// no next page and no model call, and the fixed reason when it gives no offers.
/// </summary>
public static class BoardPlanDiagnostics
{
    /// <summary>The HTML listing's item selector matched no element.</summary>
    public const string ItemSelectorMatchedNone = "item_selector_matched_none";

    /// <summary>Items matched, but the link selector found no element with an href in any of them.</summary>
    public const string LinkSelectorMatchedNone = "link_selector_matched_none";

    /// <summary>The JSON items path is missing or not an array.</summary>
    public const string ItemsPathNotArray = "items_path_not_array";

    /// <summary>The embedded-JSON selector matched no element.</summary>
    public const string EmbeddedJsonMissing = "embedded_json_missing";

    /// <summary>The response (or the embedded element's text) is not JSON.</summary>
    public const string NotJson = "not_json";

    /// <summary>The response is not an RSS or Atom feed.</summary>
    public const string NotFeed = "not_feed";

    /// <summary>The feed body is not well-formed XML even when read leniently, or declares a DTD.</summary>
    public const string FeedUnreadable = "feed_unreadable";

    /// <summary>The plan read items, but none of the checked samples has a company, location, required skill or salary.</summary>
    public const string NotJobOffers = "not_job_offers";

    /// <summary>The listing parsed but had no entries (an empty array or feed).</summary>
    public const string NoEntries = "no_entries";

    /// <summary>Entries were found, but every one failed.</summary>
    public const string AllEntriesFailed = "all_entries_failed";

    /// <summary>The first listing page could not be fetched.</summary>
    public const string ListingFetchFailed = "listing_fetch_failed";

    /// <summary>
    /// Offer pages answered (2xx) but the plan's CSS detail content selector gave no text on any of them (#476).
    /// </summary>
    public const string DetailContentEmpty = "detail_content_empty";

    /// <summary>
    /// The <see cref="DetailContentEmpty"/> reason for <paramref name="selector"/> on one sample offer page: the element
    /// count of each step of the selector (its prefixes, split at top-level descendant and child combinators; a selector
    /// list or one that can't be split gets one count). The body is only counted in, never kept or quoted.
    /// </summary>
    public static BoardPlanDiagnostic DiagnoseDetailContent(string selector, Uri url, string body)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(body);
        var page = HtmlSelectors.Parse(body, url);
        var parts = new List<SelectorPart>();
        foreach (var step in Steps(selector))
        {
            int count;
            try
            {
                count = page.Select(step).Count;
            }
            catch (ArgumentException)
            {
                parts.Clear();
                parts.Add(new SelectorPart(selector, 0));
                break;
            }

            parts.Add(new SelectorPart(step, count));
        }

        return new BoardPlanDiagnostic(DetailContentEmpty, selector) { Parts = parts };
    }

    /// <summary>The cumulative prefixes of <paramref name="selector"/> at its top-level descendant and child combinators.</summary>
    internal static IReadOnlyList<string> Steps(string selector)
    {
        var trimmed = selector.Trim();
        var steps = new List<string>();
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (quote is { } q)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == q)
                {
                    quote = null;
                }

                continue;
            }

            switch (c)
            {
                case '\\':
                    i++;
                    continue;
                case '"' or '\'':
                    quote = c;
                    continue;
                case '[' or '(':
                    depth++;
                    continue;
                case ']' or ')':
                    depth--;
                    continue;
                case ',' when depth == 0:
                    return [trimmed];
            }

            if (depth != 0 || !(char.IsWhiteSpace(c) || c is '>' or '+' or '~'))
            {
                continue;
            }

            // A run of combinator characters between two compounds.
            var start = i;
            var sibling = false;
            while (i < trimmed.Length && (char.IsWhiteSpace(trimmed[i]) || trimmed[i] is '>' or '+' or '~'))
            {
                sibling |= trimmed[i] is '+' or '~';
                i++;
            }

            if (!sibling && start > 0)
            {
                steps.Add(trimmed[..start]);
            }

            i--;
        }

        steps.Add(trimmed);
        return steps;
    }

    /// <summary>
    /// Reads <paramref name="plan"/>'s first listing page once through <paramref name="fetcher"/>: the number of offers
    /// that are not failed and, when there are none, the reason. Cancellation propagates.
    /// </summary>
    internal static async Task<(int Offers, BoardPlanDiagnostic? Reason)> DryReadAsync(
        ReadPlan plan, OfferSourceSettings settings, IPublicSourceFetcher fetcher, CancellationToken cancellationToken)
    {
        var onePage = FirstPageOnly(plan);
        var capture = new CapturingFetcher(fetcher);
        var offers = 0;
        var failed = 0;
        using (var source = new GenericBoardOfferSource(settings, onePage, _ => capture))
        {
            try
            {
                await foreach (var item in source.FetchAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (item.Offer is null)
                    {
                        failed++;
                    }
                    else
                    {
                        offers++;
                    }
                }
            }
            catch (SourceFetchFailedException failure)
            {
                return (0, new BoardPlanDiagnostic(ListingFetchFailed, Status: failure.Status));
            }
            catch (Exception exception) when (exception is InvalidDataException or XmlException)
            {
                // Diagnosed from the captured body below.
            }
        }

        if (offers > 0)
        {
            return (offers, null);
        }

        return capture.Last is { } last
            ? (0, Diagnose(plan, last.Uri, last.Body, failed))
            : (0, new BoardPlanDiagnostic(ListingFetchFailed));
    }

    /// <summary>Why <paramref name="body"/>, the first listing page of <paramref name="plan"/>, gave no offers.</summary>
    public static BoardPlanDiagnostic Diagnose(ReadPlan plan, Uri url, string body, int failedEntries)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(body);
        switch (plan.Method)
        {
            case ReadMethod.HtmlListing:
                var selectors = plan.Listing!;
                var items = HtmlSelectors.Parse(body, url).Select(selectors.ItemSelector);
                if (items.Count == 0)
                {
                    return new BoardPlanDiagnostic(ItemSelectorMatchedNone, selectors.ItemSelector, 0);
                }

                var linked = items.Any(i => !string.IsNullOrWhiteSpace((i.SelectFirst(selectors.LinkSelector) ?? (i.TagName == "a" ? i : null))?.Attribute("href")));
                return linked
                    ? new BoardPlanDiagnostic(AllEntriesFailed, null, items.Count)
                    : new BoardPlanDiagnostic(LinkSelectorMatchedNone, selectors.LinkSelector, items.Count);

            case ReadMethod.Feed:
                try
                {
                    var entries = FeedEntries.Read(body, url, new FeedEntries.State(), CancellationToken.None);
                    return entries.Count == 0 ? new BoardPlanDiagnostic(NoEntries, null, 0) : new BoardPlanDiagnostic(AllEntriesFailed, null, entries.Count);
                }
                catch (XmlException)
                {
                    return new BoardPlanDiagnostic(IsXml(body) ? NotFeed : FeedUnreadable);
                }

            default:
                if (plan.EmbeddedJsonSelector is { } selector)
                {
                    if (HtmlSelectors.Parse(body, url).SelectFirst(selector) is not { } element)
                    {
                        return new BoardPlanDiagnostic(EmbeddedJsonMissing, selector);
                    }

                    body = element.Text;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(body);
                }
                catch (JsonException)
                {
                    return new BoardPlanDiagnostic(NotJson);
                }

                using (document)
                {
                    var path = plan.Items!.ItemsPath;
                    if (GenericBoardOfferSource.Find(document.RootElement, path) is not { ValueKind: JsonValueKind.Array } array)
                    {
                        return new BoardPlanDiagnostic(ItemsPathNotArray, path);
                    }

                    var length = array.GetArrayLength();
                    return length == 0 ? new BoardPlanDiagnostic(NoEntries, null, 0) : new BoardPlanDiagnostic(AllEntriesFailed, null, Math.Max(length, failedEntries));
                }
        }
    }

    /// <summary>Whether <paramref name="body"/> is XML the feed reader can parse (leniently, no DTD), whatever its root.</summary>
    private static bool IsXml(string body)
    {
        try
        {
            FeedEntries.Parse(body);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>A copy of the plan that reads one listing page and no offer page.</summary>
    internal static ReadPlan FirstPageOnly(ReadPlan plan) => new(
        plan.Method,
        plan.BoardHost,
        plan.ListingUrlTemplate,
        new ReadPaging(plan.Paging.Start, plan.Paging.Step, 1),
        plan.Items,
        plan.SearchOptions,
        detail: null,
        plan.Listing is { } l ? new ListingSelectors(l.ItemSelector, l.LinkSelector, l.TitleSelector, l.ContentSelector, null) : null,
        plan.EmbeddedJsonSelector);

    private sealed class CapturingFetcher(IPublicSourceFetcher inner) : IPublicSourceFetcher
    {
        public (Uri Uri, string Body)? Last { get; private set; }

        public async Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            var body = await inner.FetchAsync(uri, cancellationToken).ConfigureAwait(false);
            Last = (uri, body);
            return body;
        }

        // The analyzer's fetcher outlives the dry read.
        public void Dispose()
        {
        }
    }
}
