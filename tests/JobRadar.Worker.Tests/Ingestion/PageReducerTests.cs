using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary><see cref="PageReducer"/> over made-up trimmed pages built in code (#407).</summary>
public sealed class PageReducerTests
{
    private const int Target = 10_000;

    private static string Offers(int count, string extra = "") =>
        string.Concat(Enumerable.Range(1, count).Select(i => $"<li class=\"offer\"><a href=\"/offer/{i}\">Title {i}</a> {extra}</li>"));

    [Fact]
    public void ScriptsStylesAndUnneededAttributesAreDroppedWhileLinksAndTextStay()
    {
        var html = """
            <html><head><title>Jobs</title><style>.x{color:red} STYLE-MARK</style><script>var a = "SCRIPT-MARK";</script>
            <meta name="description" content="META-MARK"></head>
            <body><!-- COMMENT-MARK --><svg><path d="SVG-MARK"/></svg><noscript>NOSCRIPT-MARK</noscript>
            <ul id="list"><li class="offer" style="color:red" onclick="ONCLICK-MARK" data-id="7"><a href="/offer/7">Title 7</a></li></ul></body></html>
            """;

        var reduced = PageReducer.Reduce(html, Target);

        foreach (var mark in new[] { "STYLE-MARK", "SCRIPT-MARK", "META-MARK", "COMMENT-MARK", "SVG-MARK", "NOSCRIPT-MARK", "ONCLICK-MARK", "style=" })
        {
            Assert.DoesNotContain(mark, reduced, StringComparison.Ordinal);
        }

        Assert.Contains("<title>Jobs</title>", reduced, StringComparison.Ordinal);
        Assert.Contains("<li class=\"offer\" data-id=\"7\"><a href=\"/offer/7\">Title 7</a></li>", reduced, StringComparison.Ordinal);
        Assert.Contains("id=\"list\"", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void HundredsOfRepeatedOfferItemsKeepTheFirstThreeAndTheExactCountOfTheDroppedOnes()
    {
        var html = $"<html><body><h1>Offers</h1><ul>{Offers(300, "Remote, B2B, Warsaw, a short description of the role")}</ul></body></html>";
        Assert.True(html.Length > Target);

        var reduced = PageReducer.Reduce(html, Target);

        Assert.True(reduced.Length <= Target, $"{reduced.Length} chars");
        var titles = Regex.Matches(reduced, @"Title (\d+)<").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["1", "2", "3"], titles);
        Assert.Matches(@"297 more similar items omitted", reduced);
        Assert.Contains("<h1>Offers</h1>", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonLdAndFrameworkStateScriptsStayAsCompactJsonWithLongArraysShortened()
    {
        var offers = string.Join(",\n  ", Enumerable.Range(1, 40).Select(i => $$"""{ "id": {{i}}, "title": "Offer {{i}}" }"""));
        var html = $$"""
            <html><head>
            <script type="application/ld+json">
              { "@context": "https://schema.org", "@type": "JobPosting", "title": "Senior .NET Engineer" }
            </script></head><body>
            <script id="__NEXT_DATA__" type="application/json">
              { "props": { "offers": [
              {{offers}}
              ] } }
            </script><script>window.tracking = "TRACKING-MARK";</script></body></html>
            """;

        var reduced = PageReducer.Reduce(html, Target);

        var document = new HtmlParser().ParseDocument(reduced);
        var ld = Assert.Single(document.QuerySelectorAll("script[type='application/ld+json']"));
        using (var json = JsonDocument.Parse(ld.TextContent))
        {
            Assert.Equal("Senior .NET Engineer", json.RootElement.GetProperty("title").GetString());
        }

        Assert.DoesNotContain("\n", ld.TextContent, StringComparison.Ordinal);
        var state = Assert.Single(document.QuerySelectorAll("script#__NEXT_DATA__[type='application/json']"));
        using (var json = JsonDocument.Parse(state.TextContent))
        {
            var items = json.RootElement.GetProperty("props").GetProperty("offers").EnumerateArray().ToList();
            Assert.Equal(4, items.Count);
            Assert.Equal("Offer 1", items[0].GetProperty("title").GetString());
            Assert.Equal("Offer 3", items[2].GetProperty("title").GetString());
            Assert.Contains("37", items[3].GetString(), StringComparison.Ordinal);
            Assert.Contains("omitted", items[3].GetString(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain("TRACKING-MARK", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void AJsonApiAnswerComesBackAsCompactJsonWithItsArrayShortened()
    {
        var api = "{\n  \"data\": [" + string.Join(", ", Enumerable.Range(1, 200).Select(i => $"{{\"id\": \"{i}\", \"title\": \"Job {i}\"}}")) + "]\n}";

        var reduced = PageReducer.Reduce(api, Target);

        using var json = JsonDocument.Parse(reduced);
        var items = json.RootElement.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(4, items.Count);
        Assert.Equal("1", items[0].GetProperty("id").GetString());
        Assert.Equal("3", items[2].GetProperty("id").GetString());
        Assert.Contains("197", items[3].GetString(), StringComparison.Ordinal);
        Assert.Contains("omitted", items[3].GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\n", reduced, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("User-agent: *\nDisallow: /private\nAllow: /offers\n")]
    [InlineData("<?xml version=\"1.0\"?>\n<rss version=\"2.0\"><channel><title>Jobs</title>\n<item><title>Engineer</title><link>https://jobs.example.test/1</link></item></channel></rss>")]
    [InlineData("<rss><channel><item><title>Engineer</title></item></channel></rss>")]
    public void RobotsTxtAndAShortFeedPassThroughUnchanged(string text)
    {
        Assert.Equal(text, PageReducer.Reduce(text, Target));
    }

    [Fact]
    public void AShortPageKeepsItsNavHeaderAndFooterLinksAndGetsNoLonger()
    {
        var html = """
            <html><head><title>Jobs</title></head><body>
              <header><a href="/">Home</a></header>
              <nav><a href="/jobs">All jobs</a> <a href="/companies">Companies</a></nav>
              <main><ul><li class="offer"><a href="/offer/1">Title 1</a></li></ul></main>
              <footer><a href="/about">About</a></footer>
            </body></html>
            """;

        var reduced = PageReducer.Reduce(html, Target);

        foreach (var link in new[] { "href=\"/\"", "href=\"/jobs\"", "href=\"/companies\"", "href=\"/about\"", "href=\"/offer/1\"" })
        {
            Assert.Contains(link, reduced, StringComparison.Ordinal);
        }

        Assert.True(Squash(reduced).Length <= Squash(html).Length, reduced);
    }

    [Fact]
    public void ALongPageLosesItsBoilerplateBeforeAnyOfferItem()
    {
        var menu = string.Concat(Enumerable.Range(1, 150).Select(i => $"<a href=\"/category/{i}\">Category number {i}</a> "));
        var html = $"""
            <html><body>
              <header role="banner">{menu}</header>
              <nav>{menu}</nav>
              <div id="cookie-banner">We use cookies. {menu}</div>
              <main><ul>{Offers(8)}</ul></main>
              <footer>{menu}</footer>
            </body></html>
            """;
        Assert.True(html.Length > Target);

        var reduced = PageReducer.Reduce(html, Target);

        Assert.True(reduced.Length <= Target, $"{reduced.Length} chars");
        Assert.DoesNotContain("/category/", reduced, StringComparison.Ordinal);
        for (var i = 1; i <= 8; i++)
        {
            Assert.Contains($"href=\"/offer/{i}\"", reduced, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("omitted", reduced, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LargePages))]
    public void AReducedPageFitsTheTargetAndParsesAgainWithoutEndingInsideATag(string kind, string page)
    {
        var reduced = PageReducer.Reduce(page, Target);

        Assert.True(reduced.Length <= Target, $"{kind}: {reduced.Length} chars");
        Assert.Contains("omitted", reduced, StringComparison.Ordinal);
        if (kind == "json")
        {
            using var _ = JsonDocument.Parse(reduced);
        }
        else
        {
            Assert.EndsWith("</html>", reduced, StringComparison.Ordinal);
            var reparsed = new HtmlParser().ParseDocument(reduced);
            Assert.Equal(reduced, reparsed.DocumentElement.OuterHtml);
        }
    }

    public static TheoryData<string, string> LargePages()
    {
        var text = string.Join(' ', Enumerable.Range(1, 6000).Select(i => $"word{i}"));
        var different = string.Concat(Enumerable.Range(1, 800).Select(i => $"<div class=\"c{i}\"><p>Paragraph <b>{i}</b> &amp; \"quoted\" text</p></div>"));
        var deep = string.Concat(Enumerable.Repeat("<div>", 50)) + text + string.Concat(Enumerable.Repeat("</div>", 50));
        var json = "{\"a\":{\"b\":\"" + text + "\",\"c\":[" + string.Join(',', Enumerable.Range(1, 4).Select(i => $"\"{text[..2000]}\"")) + "]},\"d\":\"" + text + "\"}";
        return new TheoryData<string, string>
        {
            { "html", $"<html><body>{different}</body></html>" },
            { "html", $"<html><body><p>{text}</p></body></html>" },
            { "html", $"<html><body>{deep}</body></html>" },
            { "json", json },
        };
    }

    // ---- long runs of linked items before filters and boilerplate (#455) ----------------------------------------

    [Fact]
    public void CardsWithGeneratedClassesAfterASearchFormAndAFilterPanelKeepTheFirstThreeWholeWithTheirLinksAndTheDroppedCount()
    {
        var page = $"<html><head><title>Jobs</title></head><body>{SearchForm()}{FilterPanel()}<main><div class=\"offers\">{GeneratedCards(200)}</div></main></body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        var cards = new HtmlParser().ParseDocument(reduced).QuerySelectorAll("div.offers > div").ToList();
        Assert.Equal(3, cards.Count);
        for (var i = 1; i <= 3; i++)
        {
            var card = cards[i - 1];
            Assert.Equal(CardClass(i), card.GetAttribute("class"));
            Assert.Equal([$"/offers/{i}", $"/offers/{i}"], card.QuerySelectorAll("a[href]").Select(a => a.GetAttribute("href")).ToList());
            Assert.Equal($"Invented role {i}", card.QuerySelector("h3")?.TextContent);
        }

        Assert.DoesNotContain("href=\"/offers/4\"", reduced, StringComparison.Ordinal);
        Assert.Contains("197 more similar items omitted", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void AGridOfBareLinkCardsKeepsItsFirstThreeCardsAndASecondListAfterItKeepsItsFirstItem()
    {
        var tiles = string.Concat(Enumerable.Range(1, 200).Select(i =>
            $"<a href=\"/offers/{i}\" class=\"tile-{i:x3}q\"><span>Invented tile role {i}</span><span>Invented company {i}</span></a>"));
        var featured = string.Concat(Enumerable.Range(1, 40).Select(i => $"<li class=\"pick-{i}\"><a href=\"/featured/{i}\">Featured {i}</a></li>"));
        var page = $"<html><body>{FilterPanel()}<div class=\"grid\">{tiles}</div><ul class=\"featured\">{featured}</ul></body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        var kept = new HtmlParser().ParseDocument(reduced).QuerySelectorAll("div.grid > a").ToList();
        Assert.Equal(["/offers/1", "/offers/2", "/offers/3"], kept.Select(a => a.GetAttribute("href")).ToList());
        Assert.Equal(["tile-001q", "tile-002q", "tile-003q"], kept.Select(a => a.GetAttribute("class")).ToList());
        Assert.Contains("197 more similar items omitted", reduced, StringComparison.Ordinal);
        Assert.Contains("href=\"/featured/1\"", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void ArticlesWithThreeLinksEachAfterAFilterFormKeepTheFirstThreeWholeWithAllTheirLinks()
    {
        var articles = string.Concat(Enumerable.Range(1, 200).Select(i =>
            $"<article class=\"job\"><a href=\"/offers/{i}\" class=\"logo\"><img src=\"/logo/{i}.png\" alt=\"\"></a>"
            + $"<h2><a href=\"/offers/{i}\">Invented article role {i}</a></h2><a href=\"/companies/{i}\">Invented company {i}</a></article>"));
        var page = $"<html><body>{FilterPanel()}<section class=\"results\">{articles}</section></body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        var kept = new HtmlParser().ParseDocument(reduced).QuerySelectorAll("article").ToList();
        Assert.Equal(3, kept.Count);
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(
                [$"/offers/{i}", $"/offers/{i}", $"/companies/{i}"],
                kept[i - 1].QuerySelectorAll("a[href]").Select(a => a.GetAttribute("href")).ToList());
        }

        Assert.Matches(@"</article>\[… 197 more similar items omitted\]", reduced);
    }

    [Fact]
    public void APageWithLargeScriptDataBeforeTheCardsStillKeepsTheFirstCardsLinksAndNoPlainScriptText()
    {
        var script = new StringBuilder();
        for (var i = 0; script.Length < 60_000; i++)
        {
            script.Append(FormattableString.Invariant($"<script>window.PLAINSCRIPT{i} = {{ id: {i}, label: \"invented setting {i}\" }};</script>"));
        }

        var state = "{\"props\":{\"pageProps\":{\"offers\":["
            + string.Join(',', Enumerable.Range(1, 400).Select(i => $"{{\"id\":{i},\"title\":\"State offer {i}\",\"body\":\"An invented description of the role number {i}\"}}"))
            + "]}}}";
        var page = $"<html><head><title>Jobs</title>{script}<script id=\"__STATE__\" type=\"application/json\">{state}</script></head>"
            + $"<body>{script}{SearchForm()}{FilterPanel()}<main><div class=\"offers\">{GeneratedCards(200)}</div></main>{script}</body></html>";
        Assert.True(page.Length > 100_000 + Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        for (var i = 1; i <= 3; i++)
        {
            Assert.Contains($"href=\"/offers/{i}\"", reduced, StringComparison.Ordinal);
        }

        Assert.Contains("197 more similar items omitted", reduced, StringComparison.Ordinal);
        Assert.DoesNotContain("PLAINSCRIPT", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void CardsTooLargeForThreeToFitKeepTheFirstCardWholeAndCutNoCardInTheMiddle()
    {
        var description = string.Join(' ', Enumerable.Range(1, 790).Select(i => $"w{i % 10}rd"));
        var cards = string.Concat(Enumerable.Range(1, 200).Select(i =>
            $"<div class=\"big-{i:x3}\"><a href=\"/offers/{i}\">Invented big role {i}</a><p>{description}</p></div>"));
        var page = $"<html><body>{FilterPanel()}<div class=\"offers\">{cards}</div></body></html>";
        Assert.InRange(description.Length, 3_800, 4_000);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        var kept = new HtmlParser().ParseDocument(reduced).QuerySelectorAll("div.offers > div").ToList();
        Assert.NotEmpty(kept);
        Assert.Equal("/offers/1", kept[0].QuerySelector("a")?.GetAttribute("href"));
        Assert.All(kept, card => Assert.Equal(description, card.QuerySelector("p")?.TextContent));
    }

    // ---- class-less siblings (#466) ---------------------------------------------------------------------------------

    [Fact]
    public void ALateClassLessSegmentHoldingEveryOfferCardIsNotDroppedAsARepeatOfItsUnrelatedClassLessSiblings()
    {
        // Each small segment's child shape neither contains nor is contained by its neighbour's or the cards' segment's;
        // segments 2 and 6 both hold a direct-child link (the same link path) next to different other children.
        string[] small =
        [
            "<p>Invented intro text</p>",
            "<h2>Invented heading</h2><a href=\"/about\">About us</a>",
            "<span>Invented counter</span>",
            "<ul><li>Invented tip</li></ul>",
            "<form><input type=\"text\" name=\"q\"></form>",
            "<h3>Invented help</h3><a href=\"/help\">Help</a>",
            "<img src=\"/banner.png\" alt=\"\">",
            "<section>Invented section</section>",
            "<p class=\"notice\">Invented notice</p>",
            "<table><tbody><tr><td>Invented cell</td></tr></tbody></table>",
        ];
        var cards = string.Concat(Enumerable.Range(1, 50).Select(i =>
            $"<div class=\"card\"><a href=\"/offers/{i}\">Invented streamed role {i}</a>"
            + $"<p>Remote, B2B, an invented team building invented things, number {i}, with a longer description of the role, an invented stack, invented benefits and an invented salary range for the role</p></div>"));
        var segments = small.Select((content, n) => $"<div hidden id=\"S:{n}\">{content}</div>").ToList();
        segments.Add($"<div hidden id=\"S:10\">{cards}</div>");
        segments.Add("<div hidden id=\"S:11\"><aside>Invented trailing segment</aside></div>");
        var page = $"<html><head><title>Jobs</title></head><body><h1>Offers</h1>{string.Concat(segments)}</body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        var kept = new HtmlParser().ParseDocument(reduced).QuerySelectorAll("div.card").ToList();
        Assert.Equal(3, kept.Count);
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal($"/offers/{i}", kept[i - 1].QuerySelector("a[href]")?.GetAttribute("href"));
            Assert.Equal($"Invented streamed role {i}", kept[i - 1].QuerySelector("a")?.TextContent);
        }

        Assert.DoesNotContain("href=\"/offers/4\"", reduced, StringComparison.Ordinal);
        Assert.Matches(@"role</p></div>\[… 47 more similar items omitted\]", reduced);
    }

    [Fact]
    public void FiftyClassLessListRowsOfTheSameShapeKeepTheFirstThreeAndTheCountOfTheRest()
    {
        var rows = string.Concat(Enumerable.Range(1, 50).Select(i =>
            $"<li><a href=\"/offers/{i}\">Title {i}</a> and some text: remote, B2B, Warsaw, an invented team, a longer description of the role {i}, an invented stack, an invented office, invented benefits and an invented salary range for the role in an invented city</li>"));
        var page = $"<html><body><h1>Offers</h1><ul>{rows}</ul></body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        var kept = new HtmlParser().ParseDocument(reduced).QuerySelectorAll("ul > li").ToList();
        Assert.Equal(["/offers/1", "/offers/2", "/offers/3"], kept.Select(li => li.QuerySelector("a")?.GetAttribute("href")).ToList());
        Assert.DoesNotContain("href=\"/offers/4\"", reduced, StringComparison.Ordinal);
        Assert.Contains("[… 47 more similar items omitted]", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void ClassLessListRowsWithAnOptionalSpanOnSomeRowsStillCollapseToTheFirstThree()
    {
        var rows = string.Concat(Enumerable.Range(1, 50).Select(i =>
            $"<li><a href=\"/offers/{i}\">Title {i}</a>" + (i % 4 == 0 ? "<span>New</span>" : string.Empty)
            + $" remote, B2B, Warsaw, an invented team, a longer description of the role {i} to make the row long enough, an invented stack, an invented office, invented benefits and an invented salary range for the role</li>"));
        var page = $"<html><body><h1>Offers</h1><ul>{rows}</ul></body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        AssertFitsAndRoundTrips(reduced);
        Assert.Equal(3, new HtmlParser().ParseDocument(reduced).QuerySelectorAll("ul > li").Length);
        Assert.Contains("[… 47 more similar items omitted]", reduced, StringComparison.Ordinal);
    }

    [Fact]
    public void ClassLessTableRowsWithAMissingCellOnSomeRowsStillCollapseToTheFirstThree()
    {
        var rows = string.Concat(Enumerable.Range(1, 50).Select(i =>
            $"<tr><td><a href=\"/offers/{i}\">Title {i}</a></td>" + (i % 5 == 0 ? string.Empty : "<td>Invented company</td>")
            + $"<td>remote, B2B, Warsaw, an invented team, a longer description of the role {i} to make the row long, an invented stack, an invented office, invented benefits and an invented salary range for the role</td></tr>"));
        var page = $"<html><body><h1>Offers</h1><table><tbody>{rows}</tbody></table></body></html>";
        Assert.True(page.Length > Target);

        var reduced = PageReducer.Reduce(page, Target);

        // A text note inside a table body moves out of the table when re-parsed, so this page isn't round-tripped.
        Assert.True(reduced.Length <= Target, $"{reduced.Length} chars");
        Assert.Equal(3, new HtmlParser().ParseDocument(reduced).QuerySelectorAll("tbody > tr").Length);
        Assert.Contains("[… 47 more similar items omitted]", reduced, StringComparison.Ordinal);
    }

    private static void AssertFitsAndRoundTrips(string reduced)
    {
        Assert.True(reduced.Length <= Target, $"{reduced.Length} chars");
        Assert.EndsWith("</html>", reduced, StringComparison.Ordinal);
        Assert.Equal(reduced, new HtmlParser().ParseDocument(reduced).DocumentElement.OuterHtml);
    }

    private static string SearchForm() =>
        "<form role=\"search\" class=\"search\"><input type=\"text\" name=\"q\" aria-label=\"Search\"><input type=\"text\" name=\"where\" aria-label=\"City\">"
        + "<button type=\"submit\">Search</button></form>";

    /// <summary>Unlinked filter checkboxes, each with its own class so they don't form a run: over 10,000 characters.</summary>
    private static string FilterPanel() =>
        "<aside class=\"filters\"><form class=\"filter-form\">" + string.Concat(Enumerable.Range(1, 220).Select(i =>
            $"<label class=\"flt-{i}\"><input type=\"checkbox\" name=\"tech{i}\">Invented technology {i}</label>")) + "</form></aside>";

    private static string CardClass(int i) => $"card-{i * 7919 % 4096:x3}{(char)('a' + (i % 26))}";

    /// <summary>Cards with per-item classes: a cover link and, deeper, a title link to the same offer; every 4th has a badge.</summary>
    private static string GeneratedCards(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(i =>
            $"<div class=\"{CardClass(i)}\"><a href=\"/offers/{i}\" class=\"cover-{i}\"><img src=\"/c/{i}.png\" alt=\"\"></a>"
            + (i % 4 == 0 ? "<span class=\"badge\">New</span>" : string.Empty)
            + $"<div class=\"body-{i}\"><div><div><h3><a href=\"/offers/{i}\" class=\"title-{i}\">Invented role {i}</a></h3></div></div>"
            + "<p>Remote, B2B, an invented team</p></div></div>"));

    private static string Squash(string text) => Regex.Replace(text, @"\s+", string.Empty);
}
