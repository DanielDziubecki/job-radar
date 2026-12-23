using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>The public, sandboxed selector parsing the HTML listing reader uses and offer pages reuse (#262 AC8).</summary>
public sealed class HtmlSelectorsTests
{
    private static readonly Uri BaseUrl = new("https://board.example.test/jobs/list?page=2");

    [Fact]
    public void SelectReturnsTheMatchesInDocumentOrderWithTheirRawOuterHtml()
    {
        var page = HtmlSelectors.Parse("""<ul><li class="o" data-id="1"><b>One</b></li><li class="x">no</li><li class="o" data-id="2">Two</li></ul>""", BaseUrl);

        var matches = page.Select("li.o");

        Assert.Equal(["""<li class="o" data-id="1"><b>One</b></li>""", """<li class="o" data-id="2">Two</li>"""], matches.Select(m => m.OuterHtml));
    }

    [Fact]
    public void AMatchGivesItsTrimmedTextAndAttributeValues()
    {
        var page = HtmlSelectors.Parse("<div class=\"o\" data-id=\"7\">\n   Senior <i>.NET</i> dev  \n</div>", BaseUrl);

        var match = Assert.Single(page.Select("div.o"));

        Assert.Equal("Senior .NET dev", match.Text);
        Assert.Equal("7", match.Attribute("data-id"));
        Assert.Null(match.Attribute("missing"));
    }

    [Theory]
    [InlineData("offers/1", "https://board.example.test/jobs/offers/1")]
    [InlineData("/offers/2", "https://board.example.test/offers/2")]
    [InlineData("https://board.example.test/offers/3", "https://board.example.test/offers/3")]
    [InlineData("?page=3", "https://board.example.test/jobs/list?page=3")]
    public void ALinkAttributeResolvesToAnAbsoluteUrlAgainstTheBaseUrl(string href, string expected)
    {
        var page = HtmlSelectors.Parse($"<a class=\"go\" href=\"{href}\">go</a>", BaseUrl);

        var match = Assert.Single(page.Select("a.go"));

        Assert.Equal(expected, match.ResolveLink("href")?.AbsoluteUri);
    }

    [Fact]
    public void AMissingOrEmptyLinkAttributeResolvesToNull()
    {
        var page = HtmlSelectors.Parse("""<a class="go">none</a><a class="go" href="  ">blank</a>""", BaseUrl);

        Assert.All(page.Select("a.go"), match => Assert.Null(match.ResolveLink("href")));
    }

    [Fact]
    public void SelectionWithinAMatchSearchesOnlyThatMatch()
    {
        var page = HtmlSelectors.Parse("""<div class="o"><h2>A</h2></div><div class="o"><p>no title</p></div><h2>outside</h2>""", BaseUrl);

        var items = page.Select("div.o");

        Assert.Equal("A", items[0].SelectFirst("h2")?.Text);
        Assert.Null(items[1].SelectFirst("h2"));
    }

    [Theory]
    [InlineData("div[")]
    [InlineData("::nope(")]
    [InlineData("")]
    public void AnInvalidSelectorIsRejectedWithAnArgumentError(string selector)
    {
        var page = HtmlSelectors.Parse("<div></div>", BaseUrl);

        Assert.ThrowsAny<ArgumentException>(() => page.Select(selector));
        Assert.ThrowsAny<ArgumentException>(() => HtmlSelectors.Validate(selector));
    }
}
