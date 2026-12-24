using System.Text.Json;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Reads one listing offer's full content from its own page with the plan's <see cref="DetailPart"/>, with no model
/// call. The page URL is the part's URL template with <c>{id}</c> replaced by the escaped external id, or, for a part
/// with a <see cref="DetailPart.UrlPath"/> or (in an HTML listing plan) with neither URL field, the listing payload's
/// <c>url</c>: the listing item's own link (the listing item's raw JSON is not kept).
/// The URL must be an http(s) URL without user info on the plan's board host or a subdomain, else nothing is fetched.
/// The page is fetched once through the source's <see cref="IPublicSourceFetcher"/> (pacing, public addresses,
/// redirects), which the reader does not dispose. A failure is only a fixed reason code: no URL, host or page text.
/// </summary>
public sealed class BoardOfferPageReader
{
    /// <summary>The fetch failed (HTTP error, timeout, transport, address or redirect policy).</summary>
    public const string FetchFailedReason = "fetch_failed";

    /// <summary>The page has no non-blank content at the plan's locator.</summary>
    public const string NotFoundOnPageReason = "not_found_on_page";

    /// <summary>The offer's URL is missing, malformed or off the board's hosts; it was not fetched.</summary>
    public const string HostNotAllowedReason = "host_not_allowed";

    private readonly IPublicSourceFetcher _fetcher;

    internal BoardOfferPageReader(IPublicSourceFetcher fetcher)
    {
        _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
    }

    /// <summary>
    /// Reads <paramref name="offer"/>'s page. Throws <see cref="ArgumentException"/> when the plan has no detail part;
    /// cancellation propagates as <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<OfferPageResult> ReadAsync(ReadPlan plan, SourceOffer offer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(offer);
        var detail = plan.Detail ?? throw new ArgumentException("The read plan has no detail part.", nameof(plan));
        if (PageUrl(plan, detail, offer) is not { } url)
        {
            return OfferPageResult.Failed(HostNotAllowedReason);
        }

        string body;
        try
        {
            body = await _fetcher.FetchAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (SourceFetchFailedException)
        {
            return OfferPageResult.Failed(FetchFailedReason);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var content = detail.Content.Kind == ContentLocatorKind.JsonPath
            ? JsonContent(body, detail.Content.Value)
            : HtmlContent(body, url, detail.Content.Value);
        return string.IsNullOrWhiteSpace(content) ? OfferPageResult.Failed(NotFoundOnPageReason) : OfferPageResult.Found(content);
    }

    private static Uri? PageUrl(ReadPlan plan, DetailPart detail, SourceOffer offer)
    {
        string? candidate;
        if (detail.UrlTemplate is { } template)
        {
            candidate = template.Replace(ReadPlan.IdToken, Uri.EscapeDataString(offer.ExternalId), StringComparison.Ordinal);
        }
        else
        {
            candidate = PayloadUrl(offer.Payload);
        }

        return candidate is not null
            && Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && plan.IsOnBoardHost(uri)
            ? uri
            : null;
    }

    private static string? PayloadUrl(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return GenericBoardOfferSource.Find(document.RootElement, "$.url") is { ValueKind: JsonValueKind.String } url ? url.GetString()?.Trim() : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? JsonContent(string body, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return GenericBoardOfferSource.Value(document.RootElement, path);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? HtmlContent(string body, Uri url, string selector)
    {
        try
        {
            return HtmlSelectors.Parse(body, url).SelectFirst(selector)?.Text;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>The outcome of reading an offer page: the full content, or one fixed reason code.</summary>
public sealed class OfferPageResult
{
    private OfferPageResult(string? content, string? reason)
    {
        Content = content;
        Reason = reason;
    }

    /// <summary>The offer's full content, as matched text or the JSON value; null on failure.</summary>
    public string? Content { get; }

    /// <summary>The fixed reason code on failure; null on success.</summary>
    public string? Reason { get; }

    /// <summary>Whether the content was read.</summary>
    public bool Succeeded => Reason is null;

    /// <inheritdoc />
    public override string ToString() => Reason ?? "found";

    /// <summary>The page's content was read.</summary>
    public static OfferPageResult Found(string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        return new(content, null);
    }

    /// <summary>The page couldn't be read, for a fixed reason code.</summary>
    public static OfferPageResult Failed(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(null, reason);
    }
}
