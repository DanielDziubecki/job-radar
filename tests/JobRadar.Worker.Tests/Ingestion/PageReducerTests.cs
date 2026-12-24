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

    private static string Squash(string text) => Regex.Replace(text, @"\s+", string.Empty);
}
