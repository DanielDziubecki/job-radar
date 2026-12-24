using System.Text.Json;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>The validation, JSON round trip and canonical form of <see cref="ReadPlan"/> (#261 AC1–AC4).</summary>
public sealed class ReadPlanJsonTests
{
    private const string Host = "board.example.test";

    public static TheoryData<string> PlansOfEveryMethod() => new()
    {
        nameof(ReadMethod.JsonApi),
        nameof(ReadMethod.JsonApi) + "+detail",
        nameof(ReadMethod.JsonApi) + "+embedded",
        nameof(ReadMethod.JsonApi) + "+embedded+detail",
        nameof(ReadMethod.Feed),
        nameof(ReadMethod.Feed) + "+detail",
        nameof(ReadMethod.HtmlListing),
        nameof(ReadMethod.HtmlListing) + "+detail",
        nameof(ReadMethod.HtmlListing) + "+link",
    };

    [Theory]
    [MemberData(nameof(PlansOfEveryMethod))]
    public void APlanOfEveryMethodSurvivesTheJsonRoundTripWithTheSameCanonicalForm(string variant)
    {
        var original = Plan(variant);

        var read = ReadPlan.FromJson(original.ToJson());

        Assert.Equal(original, read);
        Assert.Equal(original.ToCanonicalJson(), read.ToCanonicalJson());
        Assert.Equal(original.Method, read.Method);
        Assert.Equal(original.Detail is null, read.Detail is null);
        Assert.Equal(original.EmbeddedJsonSelector, read.EmbeddedJsonSelector);
    }

    public static TheoryData<string> StoredPlansWithoutAnEmbeddedSelector() => new()
    {
        """{"boardHost":"board.example.test","items":{"idPath":"$.id","itemsPath":"$.data","urlPath":"$.url"},"listingUrlTemplate":"https://board.example.test/api?p={page}","method":"JsonApi","paging":{"maxPages":2,"start":1,"step":1},"searchOptions":[{"criterionId":"c1","parameter":"category","value":"net"}]}""",
        """{"boardHost":"board.example.test","detail":{"content":{"kind":"JsonPath","value":"$.description"},"urlPath":"$.href"},"items":{"contentPath":"$.body","idPath":"$.id","itemsPath":"$.data","titlePath":"$.title","urlPath":"$.url"},"listingUrlTemplate":"https://board.example.test/api?p={page}","method":"JsonApi","paging":{"maxPages":2,"start":1,"step":1},"searchOptions":[]}""",
        """{"boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/feed.xml","method":"Feed","paging":{"maxPages":1,"start":1,"step":1},"searchOptions":[]}""",
        """{"boardHost":"board.example.test","detail":{"content":{"kind":"CssSelector","value":"#description"},"urlTemplate":"https://board.example.test/o/{id}"},"listingUrlTemplate":"https://board.example.test/feed?page={page}","method":"Feed","paging":{"maxPages":2,"start":1,"step":1},"searchOptions":[]}""",
        """{"boardHost":"board.example.test","listing":{"itemSelector":"li.offer","linkSelector":"a","titleSelector":"h3"},"listingUrlTemplate":"https://board.example.test/jobs/{page}","method":"HtmlListing","paging":{"maxPages":5,"start":1,"step":1},"searchOptions":[]}""",
        """{"boardHost":"board.example.test","detail":{"content":{"kind":"JsonPath","value":"$.description"},"urlPath":"$.href"},"listing":{"itemSelector":"li.offer","linkSelector":"a","nextPageSelector":"a.next"},"listingUrlTemplate":"https://board.example.test/jobs","method":"HtmlListing","paging":{"maxPages":5,"start":1,"step":1},"searchOptions":[]}""",
        """{"boardHost":"board.example.test","detail":{"content":{"kind":"CssSelector","value":"#description"}},"listing":{"itemSelector":"li.offer","linkSelector":"a","titleSelector":"h2"},"listingUrlTemplate":"https://board.example.test/jobs","method":"HtmlListing","paging":{"maxPages":1,"start":1,"step":1},"searchOptions":[]}""",
    };

    [Theory]
    [MemberData(nameof(StoredPlansWithoutAnEmbeddedSelector))]
    public void AStoredPlanWithoutAnEmbeddedSelectorRoundTripsToIdenticalJson(string stored)
    {
        var read = ReadPlan.FromJson(stored);

        Assert.Equal(stored, read.ToCanonicalJson());
        Assert.Equal(stored, read.ToJson());
        Assert.DoesNotContain("embeddedJsonSelector", read.ToJson(), StringComparison.Ordinal);
        Assert.Null(read.EmbeddedJsonSelector);
    }

    [Fact]
    public void TheCanonicalFormOfAnEmbeddedJsonPlanHasTheSelectorInOrdinalKeyOrder()
    {
        var plan = new ReadPlan(ReadMethod.JsonApi, Host, "https://board.example.test/jobs", new ReadPaging(1, 1, 1),
            new ItemLocators("$.itemListElement", "$.id", "$.url", null, null), [], null, null, "script[type=\"application/ld+json\"]");

        Assert.Equal(
            """{"boardHost":"board.example.test","embeddedJsonSelector":"script[type=\u0022application/ld\u002Bjson\u0022]","items":{"idPath":"$.id","itemsPath":"$.itemListElement","urlPath":"$.url"},"listingUrlTemplate":"https://board.example.test/jobs","method":"JsonApi","paging":{"maxPages":1,"start":1,"step":1},"searchOptions":[]}""",
            plan.ToCanonicalJson());
        Assert.Equal("script[type=\"application/ld+json\"]", ReadPlan.FromJson(plan.ToJson()).EmbeddedJsonSelector);
    }

    [Fact]
    public void PlansThatDifferOnlyInTheirEmbeddedSelectorAreNotEqual()
    {
        var plan = Plan("JsonApi+embedded");
        var other = new ReadPlan(plan.Method, plan.BoardHost, plan.ListingUrlTemplate, plan.Paging, plan.Items, plan.SearchOptions, plan.Detail, null, "script#__NEXT_DATA__");
        var without = new ReadPlan(plan.Method, plan.BoardHost, plan.ListingUrlTemplate, plan.Paging, plan.Items, plan.SearchOptions, plan.Detail);

        Assert.NotEqual(plan, other);
        Assert.NotEqual(plan, without);
        Assert.NotEqual(plan.ToCanonicalJson(), other.ToCanonicalJson());
    }

    [Theory]
    [InlineData("""{"method":"Feed","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/feed","paging":{"start":1,"step":1,"maxPages":1},"searchOptions":[],"embeddedJsonSelector":"script.secret-selector"}""")]
    [InlineData("""{"method":"HtmlListing","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":1},"listing":{"itemSelector":"li","linkSelector":"a"},"searchOptions":[],"embeddedJsonSelector":"script.secret-selector"}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"embeddedJsonSelector":" "}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"embeddedJsonSelector":"script[[secret-selector"}""")]
    public void AnEmbeddedSelectorOffAJsonApiPlanOrNotValidCssIsRejectedWithoutQuotingIt(string json)
    {
        var error = Assert.Throws<FormatException>(() => ReadPlan.FromJson(json));

        Assert.DoesNotContain("secret-selector", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReadMethod.Feed, "script.secret-selector")]
    [InlineData(ReadMethod.HtmlListing, "script.secret-selector")]
    [InlineData(ReadMethod.JsonApi, "")]
    [InlineData(ReadMethod.JsonApi, " ")]
    [InlineData(ReadMethod.JsonApi, "script[[secret-selector")]
    public void TheConstructorRefusesAnEmbeddedSelectorOffAJsonApiPlanOrNotValidCss(ReadMethod method, string selector)
    {
        var error = Assert.ThrowsAny<ArgumentException>(() => new ReadPlan(method, Host, "https://board.example.test/jobs", new ReadPaging(1, 1, 1),
            method == ReadMethod.JsonApi ? new ItemLocators("$.data", "$.id", "$.url", null, null) : null, [], null,
            method == ReadMethod.HtmlListing ? new ListingSelectors("li", "a", null, null, null) : null, selector));

        Assert.DoesNotContain("secret-selector", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnHtmlListingPlanWhoseDetailHasNeitherUrlFieldIsAcceptedAndKeepsOnlyItsContent()
    {
        var plan = Plan("HtmlListing+link");

        Assert.NotNull(plan.Detail);
        Assert.Null(plan.Detail.UrlPath);
        Assert.Null(plan.Detail.UrlTemplate);
        Assert.Equal(new ContentLocator(ContentLocatorKind.CssSelector, "#description"), plan.Detail.Content);
        Assert.Contains(""""detail":{"content":{"kind":"CssSelector","value":"#description"}}"""", plan.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnHtmlListingPlanWithBothDetailUrlFieldsExplicitlyNullIsReadWithBothNull()
    {
        var read = ReadPlan.FromJson("""{"method":"HtmlListing","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":1},"listing":{"itemSelector":"li.offer","linkSelector":"a"},"searchOptions":[],"detail":{"urlPath":null,"urlTemplate":null,"content":{"kind":"CssSelector","value":"section.description"}}}""");

        Assert.NotNull(read.Detail);
        Assert.Null(read.Detail.UrlPath);
        Assert.Null(read.Detail.UrlTemplate);
        Assert.Equal(new ContentLocator(ContentLocatorKind.CssSelector, "section.description"), read.Detail.Content);
    }

    [Theory]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"urlPath":null,"urlTemplate":null,"content":{"kind":"CssSelector","value":"main"}}}""")]
    [InlineData("""{"method":"Feed","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/feed","paging":{"start":1,"step":1,"maxPages":1},"searchOptions":[],"detail":{"content":{"kind":"CssSelector","value":"main"}}}""")]
    public void AJsonApiOrFeedPlanWhoseDetailHasNeitherUrlFieldIsRejectedWithTheFixedMessage(string json)
    {
        var error = Assert.Throws<FormatException>(() => ReadPlan.FromJson(json));

        Assert.Equal("The read plan JSON breaks a domain rule.", error.Message);
        Assert.DoesNotContain("example.test", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRoundTripKeepsEveryValueOfTheParts()
    {
        var read = ReadPlan.FromJson(Plan("JsonApi+detail").ToJson());

        Assert.Equal(Host, read.BoardHost);
        Assert.Equal("https://api.board.example.test/jobs?page={page}", read.ListingUrlTemplate);
        Assert.Equal(new ReadPaging(0, 50, 3), read.Paging);
        Assert.Equal(new ItemLocators("$.data.items", "$.id", "$.links.self", "$.title", "$.body"), read.Items);
        Assert.Equal([new PlanSearchOption("category", "net", "c1"), new PlanSearchOption("remote", "true", "c2")], read.SearchOptions);
        Assert.Equal(new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "article.offer")), read.Detail);
    }

    [Fact]
    public void KeyOrderAndWhitespaceDoNotChangeTheCanonicalForm()
    {
        const string first = """
            {"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?p={page}",
             "paging":{"start":1,"step":1,"maxPages":2},
             "items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},
             "searchOptions":[{"parameter":"category","value":"net","criterionId":"c1"}],
             "detail":{"urlPath":"$.href","content":{"kind":"JsonPath","value":"$.description"}}}
            """;
        const string second = """
            {
              "detail": { "content": { "value": "$.description", "kind": "JsonPath" }, "urlPath": "$.href" },
              "searchOptions": [ { "criterionId": "c1", "value": "net", "parameter": "category" } ],
              "items": { "urlPath": "$.url", "idPath": "$.id", "itemsPath": "$.data" },
              "paging": { "maxPages": 2, "step": 1, "start": 1 },
              "listingUrlTemplate": "https://board.example.test/api?p={page}",
              "boardHost": "board.example.test",
              "method": "JsonApi"
            }
            """;

        var a = ReadPlan.FromJson(first);
        var b = ReadPlan.FromJson(second);

        Assert.Equal(a.ToCanonicalJson(), b.ToCanonicalJson());
        Assert.Equal(a, b);
    }

    [Fact]
    public void TheCanonicalFormHasOrdinalKeyOrderStringEnumsAndNoWhitespace()
    {
        var plan = new ReadPlan(ReadMethod.Feed, Host, "https://board.example.test/feed.xml", new ReadPaging(1, 1, 1), null, [], null);

        Assert.Equal(
            """{"boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/feed.xml","method":"Feed","paging":{"maxPages":1,"start":1,"step":1},"searchOptions":[]}""",
            plan.ToCanonicalJson());
    }

    [Fact]
    public void PlansThatDifferInAValueOrInTheOrderOfTheirSearchOptionsHaveDifferentCanonicalForms()
    {
        var plan = Plan("JsonApi");
        var otherValue = new ReadPlan(plan.Method, plan.BoardHost, plan.ListingUrlTemplate, new ReadPaging(0, 50, 4), plan.Items, plan.SearchOptions, plan.Detail);
        var otherOrder = new ReadPlan(plan.Method, plan.BoardHost, plan.ListingUrlTemplate, plan.Paging, plan.Items, plan.SearchOptions.Reverse(), plan.Detail);
        var otherOption = new ReadPlan(plan.Method, plan.BoardHost, plan.ListingUrlTemplate, plan.Paging, plan.Items,
            [new PlanSearchOption("category", "java", "c1"), new PlanSearchOption("remote", "true", "c2")], plan.Detail);

        Assert.NotEqual(plan.ToCanonicalJson(), otherValue.ToCanonicalJson());
        Assert.NotEqual(plan.ToCanonicalJson(), otherOrder.ToCanonicalJson());
        Assert.NotEqual(plan.ToCanonicalJson(), otherOption.ToCanonicalJson());
        Assert.NotEqual(plan, otherOrder);
    }

    [Theory]
    [InlineData("https://evil.example.test/jobs?page={page}")]
    [InlineData("https://board.example.test.evil.test/jobs?page={page}")]
    [InlineData("https://notboard.example.test/jobs?page={page}")]
    [InlineData("ftp://board.example.test/jobs?page={page}")]
    [InlineData("file://board.example.test/jobs?page={page}")]
    [InlineData("javascript:alert({page})")]
    [InlineData("https://user:pw@board.example.test/jobs?page={page}")]
    [InlineData("/jobs?page={page}")]
    public void AListingTemplateOffTheBoardHostOrNotHttpIsRejectedWithoutQuotingIt(string template)
    {
        var built = Assert.ThrowsAny<ArgumentException>(() => JsonApiPlan(template, detailTemplate: null));
        Assert.DoesNotContain(template, built.Message, StringComparison.Ordinal);

        var json = JsonApiJson(template, "https://board.example.test/offers/{id}");
        var read = Assert.Throws<FormatException>(() => ReadPlan.FromJson(json));
        Assert.DoesNotContain(template, read.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example.test/offers/{id}")]
    [InlineData("https://board.example.test.evil.test/offers/{id}")]
    [InlineData("ftp://board.example.test/offers/{id}")]
    [InlineData("file://board.example.test/offers/{id}")]
    [InlineData("javascript:open({id})")]
    [InlineData("https://user@board.example.test/offers/{id}")]
    public void ADetailTemplateOffTheBoardHostOrNotHttpIsRejectedWithoutQuotingIt(string template)
    {
        var built = Assert.ThrowsAny<ArgumentException>(() => JsonApiPlan("https://board.example.test/jobs?page={page}", template));
        Assert.DoesNotContain(template, built.Message, StringComparison.Ordinal);

        var json = JsonApiJson("https://board.example.test/jobs?page={page}", template);
        var read = Assert.Throws<FormatException>(() => ReadPlan.FromJson(json));
        Assert.DoesNotContain(template, read.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://board.example.test/jobs?page={page}", "https://board.example.test/offers/{id}")]
    [InlineData("https://jobs.board.example.test/jobs?page={page}", "http://jobs.board.example.test/offers/{id}")]
    [InlineData("http://api.jobs.board.example.test/v1/{page}", "https://www.board.example.test/o/{id}")]
    public void TemplatesOnTheBoardHostOrItsSubdomainsAreAccepted(string listing, string detail)
    {
        var plan = JsonApiPlan(listing, detail);

        Assert.Equal(plan, ReadPlan.FromJson(JsonApiJson(listing, detail)));
    }

    [Theory]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":0},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":21},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":-1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":0,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data[*]","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$..id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url","titlePath":"$.a[?(@.x)]"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[{"parameter":"q","value":"a","criterionId":"c1"},{"parameter":"q","value":"b","criterionId":"c2"}]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[{"parameter":"q","value":"a","criterionId":" "}]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[{"parameter":"","value":"a","criterionId":"c1"}]}""")]
    [InlineData("""{"method":"Scrape","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"urlPath":"$.href","content":{"kind":"XPath","value":"//div"}}}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"urlPath":"$.href","content":{"kind":"CssSelector","value":" "}}}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"content":{"kind":"JsonPath","value":"$.body"}}}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"urlPath":"$.href","urlTemplate":"https://board.example.test/o/{id}","content":{"kind":"JsonPath","value":"$.body"}}}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"urlTemplate":"https://board.example.test/o/1","content":{"kind":"JsonPath","value":"$.body"}}}""")]
    [InlineData("""{"method":"Feed","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"Board.Example.Test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"https://board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"extra":true}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2,"size":5},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""")]
    [InlineData("""{"method":1,"boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"searchOptions":[]}""")]
    [InlineData("""{"method":"Feed","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/?p={page}","paging":{"start":1,"step":1,"maxPages":2},"searchOptions":[null]}""")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("")]
    public void JsonThatBreaksADomainRuleIsRejected(string json)
    {
        Assert.Throws<FormatException>(() => ReadPlan.FromJson(json));
    }

    [Fact]
    public void APlanWhoseItemsPathHasQuotedNamesAndIndexesSurvivesTheJsonRoundTripUnchanged()
    {
        const string json = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/jobs","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$['@graph'][3].itemListElement","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""";

        var plan = ReadPlan.FromJson(json);
        var again = ReadPlan.FromJson(plan.ToJson());

        Assert.Equal("$['@graph'][3].itemListElement", plan.Items!.ItemsPath);
        Assert.Equal(plan.ToCanonicalJson(), again.ToCanonicalJson());
        Assert.Equal(plan.ToCanonicalJson(), ReadPlan.FromJson(plan.ToCanonicalJson()).ToCanonicalJson());
    }

    [Theory]
    [InlineData("$")]
    [InlineData("$[0]")]
    [InlineData("$.data[2].id")]
    [InlineData("$['@id']")]
    [InlineData("$['job title'].x[10]")]
    [InlineData("$['@graph'][3].itemListElement")]
    public void PathsThatMixDotNamesIndexesAndQuotedNamesAreAcceptedUnchanged(string path)
    {
        var locators = new ItemLocators(path, path, path, path, path);
        var content = new ContentLocator(ContentLocatorKind.JsonPath, path);

        Assert.Equal(path, locators.ItemsPath);
        Assert.Equal(path, locators.IdPath);
        Assert.Equal(path, locators.ContentPath);
        Assert.Equal(path, content.Value);
    }

    [Theory]
    [InlineData("$.data[*]")]
    [InlineData("$..id")]
    [InlineData("$.a[?(@.x)]")]
    [InlineData("$[-1]")]
    [InlineData("$[0:2]")]
    [InlineData("$[0,1]")]
    [InlineData("$[\"a\"]")]
    [InlineData("$['a")]
    [InlineData("$['']")]
    [InlineData("$[]")]
    [InlineData("id")]
    [InlineData("$.a['b'c']")]
    public void PathsOutsideTheSubsetAreRejectedWithAFixedMessage(string path)
    {
        var json = JsonSerializer.Serialize(new
        {
            method = "JsonApi",
            boardHost = Host,
            listingUrlTemplate = "https://board.example.test/jobs",
            paging = new { start = 1, step = 1, maxPages = 1 },
            items = new { itemsPath = "$.data", idPath = path, urlPath = "$.url" },
            searchOptions = Array.Empty<object>(),
        });

        var read = Assert.Throws<FormatException>(() => ReadPlan.FromJson(json));
        var built = Assert.ThrowsAny<ArgumentException>(() => new ItemLocators(path, "$.id", "$.url", null, null));

        Assert.Equal("The read plan JSON breaks a domain rule.", read.Message);
        Assert.StartsWith("A JSON path is missing or outside the supported subset.", built.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheConstructorRefusesAnInvalidState()
    {
        Assert.ThrowsAny<ArgumentException>(() => new ReadPaging(1, 1, 21));
        Assert.ThrowsAny<ArgumentException>(() => new PlanSearchOption("q", "a", ""));
        Assert.ThrowsAny<ArgumentException>(() => new ReadPlan(ReadMethod.JsonApi, Host, "https://board.example.test/?p={page}", new ReadPaging(1, 1, 2), null, [], null));
        Assert.ThrowsAny<ArgumentException>(() => new ReadPlan(ReadMethod.Feed, Host, "https://board.example.test/feed", new ReadPaging(1, 1, 2), null, [], null));
        var noUrl = new DetailPart(null, null, new ContentLocator(ContentLocatorKind.CssSelector, "main"));
        Assert.ThrowsAny<ArgumentException>(() => new ReadPlan(ReadMethod.JsonApi, Host, "https://board.example.test/jobs", new ReadPaging(1, 1, 1),
            new ItemLocators("$.data", "$.id", "$.url", null, null), [], noUrl));
        Assert.ThrowsAny<ArgumentException>(() => new ReadPlan(ReadMethod.Feed, Host, "https://board.example.test/feed", new ReadPaging(1, 1, 1), null, [], noUrl));
        Assert.ThrowsAny<ArgumentException>(() => new DetailPart("$.href", "https://board.example.test/o/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "main")));
        Assert.ThrowsAny<ArgumentException>(() => new DetailPart(null, "https://board.example.test/o/1", new ContentLocator(ContentLocatorKind.CssSelector, "main")));
    }

    private static ReadPlan Plan(string variant)
    {
        var withDetail = variant.EndsWith("+detail", StringComparison.Ordinal);
        if (variant == nameof(ReadMethod.HtmlListing) + "+link")
        {
            return new ReadPlan(ReadMethod.HtmlListing, Host, "https://board.example.test/jobs", new ReadPaging(1, 1, 1), null, [],
                new DetailPart(null, null, new ContentLocator(ContentLocatorKind.CssSelector, "#description")),
                new ListingSelectors("li.offer", "a", "h2", null, null));
        }

        var embedded = variant.Contains("+embedded", StringComparison.Ordinal) ? "script[type=\"application/ld+json\"]" : null;
        var method = Enum.Parse<ReadMethod>(variant.Split('+')[0]);
        PlanSearchOption[] options = [new PlanSearchOption("category", "net", "c1"), new PlanSearchOption("remote", "true", "c2")];
        return method switch
        {
            ReadMethod.JsonApi => new ReadPlan(method, Host, "https://api.board.example.test/jobs?page={page}", new ReadPaging(0, 50, 3),
                new ItemLocators("$.data.items", "$.id", "$.links.self", "$.title", "$.body"), options,
                withDetail ? new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "article.offer")) : null,
                null, embedded),
            ReadMethod.Feed => new ReadPlan(method, Host, "https://board.example.test/feed?page={page}", new ReadPaging(1, 1, 2), null, options,
                withDetail ? new DetailPart(null, "https://jobs.board.example.test/o/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "#description")) : null),
            _ => new ReadPlan(method, Host, "https://board.example.test/jobs/{page}", new ReadPaging(1, 1, 5), null, [],
                withDetail ? new DetailPart("$.href", null, new ContentLocator(ContentLocatorKind.JsonPath, "$.description")) : null,
                new ListingSelectors("li.offer", "a", "h3", null, null)),
        };
    }

    private static ReadPlan JsonApiPlan(string listing, string? detailTemplate) => new(
        ReadMethod.JsonApi, Host, listing, new ReadPaging(1, 1, 2), new ItemLocators("$.data", "$.id", "$.url", null, null), [],
        detailTemplate is null ? null : new DetailPart(null, detailTemplate, new ContentLocator(ContentLocatorKind.CssSelector, "main")));

    private static string JsonApiJson(string listing, string detailTemplate) => System.Text.Json.JsonSerializer.Serialize(new
    {
        method = "JsonApi",
        boardHost = Host,
        listingUrlTemplate = listing,
        paging = new { start = 1, step = 1, maxPages = 2 },
        items = new { itemsPath = "$.data", idPath = "$.id", urlPath = "$.url" },
        searchOptions = Array.Empty<object>(),
        detail = new { urlTemplate = detailTemplate, content = new { kind = "CssSelector", value = "main" } },
    });
}
