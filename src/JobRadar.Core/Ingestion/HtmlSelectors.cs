using AngleSharp.Css.Parser;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Sandboxed HTML parsing with CSS selectors, shared by the HTML listing reader and offer-page reading. The parser has
/// no loader and no scripting: parsing never fetches a resource (scripts, images, stylesheets, frames) and never runs a
/// script. The parser's own types stay inside; callers get <see cref="HtmlPage"/> and <see cref="HtmlMatch"/>.
/// </summary>
public static class HtmlSelectors
{
    /// <summary>Parses <paramref name="html"/>; links resolve against <paramref name="baseUrl"/>.</summary>
    public static HtmlPage Parse(string html, Uri baseUrl)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(baseUrl);
        if (!baseUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("The base URL must be absolute.", nameof(baseUrl));
        }

        // A parser without a browsing context of its own: no loader, no scripting, no CSS resources.
        var document = new HtmlParser().ParseDocument(html);
        return new HtmlPage(document, baseUrl);
    }

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="selector"/> is a valid CSS selector. The message never quotes it.</summary>
    public static void Validate(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector) || new CssSelectorParser().ParseSelector(selector) is null)
        {
            throw new ArgumentException("A CSS selector is missing or invalid.", nameof(selector));
        }
    }

    internal static HtmlMatch? SelectFirstIn(IParentNode node, string selector, Uri baseUrl)
    {
        Validate(selector);
        try
        {
            return node.QuerySelector(selector) is { } element ? new HtmlMatch(element, baseUrl) : null;
        }
        catch (DomException)
        {
            throw new ArgumentException("A CSS selector is missing or invalid.", nameof(selector));
        }
    }

    internal static IReadOnlyList<HtmlMatch> SelectIn(IParentNode node, string selector, Uri baseUrl)
    {
        Validate(selector);
        try
        {
            return node.QuerySelectorAll(selector).Select(e => new HtmlMatch(e, baseUrl)).ToList();
        }
        catch (DomException)
        {
            throw new ArgumentException("A CSS selector is missing or invalid.", nameof(selector));
        }
    }
}

/// <summary>A parsed HTML page.</summary>
public sealed class HtmlPage
{
    private readonly IDocument _document;

    internal HtmlPage(IDocument document, Uri baseUrl)
    {
        _document = document;
        BaseUrl = baseUrl;
    }

    /// <summary>The URL links resolve against.</summary>
    public Uri BaseUrl { get; }

    /// <summary>The elements matching <paramref name="selector"/>, in document order; throws <see cref="ArgumentException"/> on an invalid selector.</summary>
    public IReadOnlyList<HtmlMatch> Select(string selector) => HtmlSelectors.SelectIn(_document, selector, BaseUrl);

    /// <summary>The first element matching <paramref name="selector"/>, or null.</summary>
    public HtmlMatch? SelectFirst(string selector) => HtmlSelectors.SelectFirstIn(_document, selector, BaseUrl);
}

/// <summary>One matched element: its raw outer HTML, its trimmed text and its attributes.</summary>
public sealed class HtmlMatch
{
    private readonly IElement _element;
    private readonly Uri _baseUrl;

    internal HtmlMatch(IElement element, Uri baseUrl)
    {
        _element = element;
        _baseUrl = baseUrl;
    }

    /// <summary>The element's tag name, lower-case.</summary>
    public string TagName => _element.LocalName;

    /// <summary>The element's outer HTML as the parser serialises it.</summary>
    public string OuterHtml => _element.OuterHtml;

    /// <summary>The element's text content, trimmed.</summary>
    public string Text => _element.TextContent.Trim();

    /// <summary>The value of an attribute, or null when absent.</summary>
    public string? Attribute(string name) => _element.GetAttribute(name);

    /// <summary>An attribute's value resolved against the page URL, or null when it is absent, blank or not a URL.</summary>
    public Uri? ResolveLink(string attribute)
    {
        var value = Attribute(attribute)?.Trim();
        if (string.IsNullOrEmpty(value) || !Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var uri))
        {
            return null;
        }

        return uri.IsAbsoluteUri ? uri : Uri.TryCreate(_baseUrl, uri, out var resolved) ? resolved : null;
    }

    /// <summary>The elements inside this one matching <paramref name="selector"/>, in document order.</summary>
    public IReadOnlyList<HtmlMatch> Select(string selector) => HtmlSelectors.SelectIn(_element, selector, _baseUrl);

    /// <summary>The first element inside this one matching <paramref name="selector"/>, or null.</summary>
    public HtmlMatch? SelectFirst(string selector) => HtmlSelectors.SelectFirstIn(_element, selector, _baseUrl);
}
