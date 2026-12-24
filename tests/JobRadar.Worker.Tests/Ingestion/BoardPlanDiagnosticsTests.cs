using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary><see cref="BoardPlanDiagnostics.Diagnose"/>: the fixed reason a plan's first listing page gave no offers (#410).</summary>
public sealed class BoardPlanDiagnosticsTests
{
    private const string Host = "jobs.example.test";
    private static readonly Uri Listing = new($"https://{Host}/jobs");

    private static ReadPlan Html(string item, string link) => new(
        ReadMethod.HtmlListing, Host, Listing.AbsoluteUri, new ReadPaging(1, 1, 1), null, [], null, new ListingSelectors(item, link, null, null, null));

    private static ReadPlan Json(string itemsPath, string? embedded = null) => new(
        ReadMethod.JsonApi, Host, Listing.AbsoluteUri, new ReadPaging(1, 1, 1), new ItemLocators(itemsPath, "$.id", "$.url", null, null), [], null, null, embedded);

    private static readonly ReadPlan Feed = new(ReadMethod.Feed, Host, Listing.AbsoluteUri, new ReadPaging(1, 1, 1), null, [], null);

    [Fact]
    public void AnItemSelectorThatMatchesNoElementIsItemSelectorMatchedNoneNamingTheSelector()
    {
        var reason = BoardPlanDiagnostics.Diagnose(Html("li.offer", "a"), Listing, "<ul><li class=\"job\"><a href=\"/1\">x</a></li></ul>", 0);

        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.ItemSelectorMatchedNone, "li.offer", 0), reason);
        Assert.Equal("the item selector \"li.offer\" matched 0 elements (0 items).", reason.Sentence());
    }

    [Fact]
    public void ALinkSelectorThatMatchesNothingInTheItemsIsLinkSelectorMatchedNoneWithTheItemCount()
    {
        var reason = BoardPlanDiagnostics.Diagnose(Html("li.job", "a.apply"), Listing, "<ul><li class=\"job\"><a href=\"/1\">x</a></li><li class=\"job\">y</li></ul>", 2);

        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.LinkSelectorMatchedNone, "a.apply", 2), reason);
        Assert.Contains("\"a.apply\" matched nothing with an href in 2 items", reason.Sentence(), StringComparison.Ordinal);
    }

    [Fact]
    public void ItemsWithLinksThatAllFailAreAllEntriesFailedWithTheCount()
    {
        var reason = BoardPlanDiagnostics.Diagnose(Html("li.job", "a"), Listing, "<ul><li class=\"job\"><a href=\"https://other.test/1\">x</a></li></ul>", 1);

        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.AllEntriesFailed, null, 1), reason);
    }

    [Theory]
    [InlineData("""{"results":[]}""")]
    [InlineData("""{"data":{"a":1}}""")]
    public void AMissingOrNonArrayItemsPathIsItemsPathNotArrayNamingThePath(string body)
    {
        var reason = BoardPlanDiagnostics.Diagnose(Json("$.data"), Listing, body, 0);

        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.ItemsPathNotArray, "$.data"), reason);
    }

    [Fact]
    public void AnEmptyItemsArrayIsNoEntries()
    {
        Assert.Equal(BoardPlanDiagnostics.NoEntries, BoardPlanDiagnostics.Diagnose(Json("$.data"), Listing, """{"data":[]}""", 0).Code);
    }

    [Fact]
    public void AMissingEmbeddedJsonElementIsEmbeddedJsonMissingNamingTheSelector()
    {
        var reason = BoardPlanDiagnostics.Diagnose(Json("$.jobs", "script#__NEXT_DATA__"), Listing, "<html><body>nothing</body></html>", 0);

        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.EmbeddedJsonMissing, "script#__NEXT_DATA__"), reason);
    }

    [Fact]
    public void ABodyThatIsNotJsonIsNotJson()
    {
        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.NotJson), BoardPlanDiagnostics.Diagnose(Json("$.data"), Listing, "<html>x</html>", 0));
    }

    [Fact]
    public void ABodyThatIsNotAFeedIsNotFeed()
    {
        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.NotFeed), BoardPlanDiagnostics.Diagnose(Feed, Listing, "<html>x</html>", 0));
    }

    [Theory]
    [InlineData("this is not xml PAGE-TEXT-MARK")]
    [InlineData("<feed xmlns='http://www.w3.org/2005/Atom'><entry><title>PAGE-TEXT-MARK</title>")]
    [InlineData("<?xml version='1.0'?><!DOCTYPE feed [ <!ENTITY e SYSTEM 'https://example.invalid/e.txt'> ]><feed xmlns='http://www.w3.org/2005/Atom'><title>PAGE-TEXT-MARK &e;</title></feed>")]
    public void AFeedBodyThatStaysUnreadableIsFeedUnreadableWithItsOwnFixedSentence(string body)
    {
        var reason = BoardPlanDiagnostics.Diagnose(Feed, Listing, body, 0);

        Assert.Equal(new BoardPlanDiagnostic(BoardPlanDiagnostics.FeedUnreadable), reason);
        Assert.Equal("feed_unreadable", reason.Code);
        Assert.NotEqual(new BoardPlanDiagnostic(BoardPlanDiagnostics.NotFeed).Sentence(), reason.Sentence());
        Assert.DoesNotContain("PAGE-TEXT-MARK", reason.Sentence(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheNotJobOffersSentenceCarriesOnlyTheCountOfCheckedSamples()
    {
        var reason = new BoardPlanDiagnostic(BoardPlanDiagnostics.NotJobOffers, Count: 3);

        Assert.Equal("not_job_offers", reason.Code);
        Assert.Contains(" 3 ", reason.Sentence(), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedListingFetchSentenceCarriesTheHttpStatus()
    {
        Assert.Equal(
            "the listing fetch failed with HTTP status 404.",
            new BoardPlanDiagnostic(BoardPlanDiagnostics.ListingFetchFailed, Status: 404).Sentence());
    }

    // ---- #476: an offer-page selector that reads no text -----------------------------------------------------

    private const string StreamedMarker = "MADE-UP-STREAMED-TEXT";

    /// <summary>A streamed page: an empty main, then the offer in an article after it.</summary>
    private const string StreamedPage =
        $"<html><body><main></main><article><h1>{StreamedMarker}</h1><p>{StreamedMarker} body</p></article></body></html>";

    private static readonly Uri OfferPage = new("https://board.example.test/o/1");

    [Fact]
    public void AStreamedPageGivesDetailContentEmptyWithTheCountOfEachDescendantStep()
    {
        var reason = BoardPlanDiagnostics.DiagnoseDetailContent("main article", OfferPage, StreamedPage);

        Assert.Equal("detail_content_empty", reason.Code);
        Assert.Equal("main article", reason.Target);
        Assert.Equal([new SelectorPart("main", 1), new SelectorPart("main article", 0)], reason.Parts);
    }

    [Fact]
    public void AChildCombinatorSelectorIsSplitIntoItsCumulativeSteps()
    {
        var reason = BoardPlanDiagnostics.DiagnoseDetailContent("body > main  article", OfferPage, StreamedPage);

        Assert.Equal(
            [new SelectorPart("body", 1), new SelectorPart("body > main", 1), new SelectorPart("body > main  article", 0)],
            reason.Parts);
    }

    [Fact]
    public void ASelectorListGetsOneCountForTheWholeSelector()
    {
        var reason = BoardPlanDiagnostics.DiagnoseDetailContent("main p, main h1", OfferPage, StreamedPage);

        Assert.Equal([new SelectorPart("main p, main h1", 0)], reason.Parts);
    }

    [Fact]
    public void TheDetailContentEmptySentenceHoldsTheQuotedPartsTheirCountsAndTheVisualParentHintButNoPageText()
    {
        var sentence = BoardPlanDiagnostics.DiagnoseDetailContent("main article", OfferPage, StreamedPage).Sentence();

        Assert.Equal(
            "the offer pages answered, but the detail content selector \"main article\" gave no text on any of them. "
                + "On one sample offer page its parts match: \"main\" 1 element, \"main article\" 0 elements. "
                + "An element may sit outside its visual parent in the HTML (for example on a streamed page), "
                + "so a short selector on the content itself is safer than one through its ancestors.",
            sentence);
        Assert.DoesNotContain(StreamedMarker, sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void NoSentenceQuotesThePageText()
    {
        const string marker = "PAGE-TEXT-MARK";
        var body = $"<html><body>{marker}<ul><li class=\"job\">{marker}</li></ul><script id=\"d\">{marker}</script></body></html>";
        var reasons = new[]
        {
            BoardPlanDiagnostics.Diagnose(Html("li.offer", "a"), Listing, body, 0),
            BoardPlanDiagnostics.Diagnose(Html("li.job", "a"), Listing, body, 0),
            BoardPlanDiagnostics.Diagnose(Json("$.data"), Listing, body, 0),
            BoardPlanDiagnostics.Diagnose(Json("$.data", "script#d"), Listing, body, 0),
            BoardPlanDiagnostics.Diagnose(Feed, Listing, body, 0),
        };

        Assert.All(reasons, r => Assert.DoesNotContain(marker, r.Sentence(), StringComparison.Ordinal));
    }
}
