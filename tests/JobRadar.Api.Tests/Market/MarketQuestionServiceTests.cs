using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using JobRadar.Core.Market;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Api.Tests.Market;

/// <summary>
/// #129: the market-question workflow over a real HybridRetriever and MarketAggregates on Postgres, with one scripted
/// fake chat client per step and the embedded prompts.
/// </summary>
public sealed class MarketQuestionServiceTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Query = "LangGraph";
    private const string Model = "fake/embed";
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);

    // ---- AC1: a lookup answer cites only retrieved offers ----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALookupAnswerCitesOnlyRetrievedOfferUrlsWithTheirTitles()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await SeedOfferAsync(db, "LangGraph Engineer Acme");
        var second = await SeedOfferAsync(db, "LangGraph Developer Beta");
        var steps = Steps.Lookup(answer: Claims(
            ("Acme hires a LangGraph engineer.", [first.Url]),
            ("Beta hires a LangGraph developer.", [second.Url])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync(Query, CancellationToken.None);

        Assert.Equal(MarketAnswerStatus.Answered, answer.Status);
        Assert.False(string.IsNullOrWhiteSpace(answer.Text));
        // Seeded URLs are random GUIDs, so both sides are put in URL order before comparing.
        (string Url, string Title)[] expected = [(first.Url, "LangGraph Engineer Acme"), (second.Url, "LangGraph Developer Beta")];
        Assert.Equal(
            expected.OrderBy(c => c.Url, StringComparer.Ordinal),
            answer.Citations.Select(c => (c.Url, c.Title)).OrderBy(c => c.Url, StringComparer.Ordinal));
        Assert.Empty(answer.SqlResults);
    }

    // ---- AC2: aggregate numbers come from SQL, not the model -------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAggregateAnswerShowsTheSqlCountAndDropsTheClaimWithAnotherNumber()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        for (var i = 0; i < 4; i++)
        {
            await SeedOfferAsync(db, $"LangGraph Offer {i}");
        }

        var steps = Steps.Aggregate("count_offers", answer: Claims(
            ("The archive holds 4 matching offers.", ["sql:1"]),
            ("The archive holds 57 matching offers.", ["sql:1"])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync("How many LangGraph offers are there?", CancellationToken.None);

        Assert.Equal(MarketAnswerStatus.Answered, answer.Status);
        var table = Assert.Single(answer.SqlResults);
        Assert.Equal([["4"]], table.Rows.Select(r => r.ToArray()));
        Assert.Contains("The archive holds 4 matching offers.", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("57", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(table.Rows.SelectMany(r => r), cell => cell.Contains("57", StringComparison.Ordinal));
        Assert.Empty(answer.Citations);
    }

    // ---- AC3: uncited and fabricated claims are dropped ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUncitedClaimAndAClaimCitingAFabricatedUrlAreDropped()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "LangGraph Engineer Acme");
        const string fabricated = "https://fabricated.example.test/offers/999";
        var steps = Steps.Lookup(answer: Claims(
            ("Acme hires a LangGraph engineer.", [offer.Url]),
            ("Everyone is hiring LangGraph people.", []),
            ("Gamma pays 400 PLN per hour.", [fabricated])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync(Query, CancellationToken.None);

        Assert.Equal("Acme hires a LangGraph engineer.", answer.Text);
        var citation = Assert.Single(answer.Citations);
        Assert.Equal(offer.Url, citation.Url);
        Assert.DoesNotContain(answer.Citations, c => c.Url == fabricated);
    }

    // ---- AC4: no matching offers, or too small a sample, is NotEnoughData without an answer call --------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FiltersMatchingNoOfferGiveNotEnoughDataAndTheAnswerStepIsNeverCalled()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedOfferAsync(db, "LangGraph Engineer Acme", locations: ["Warszawa"]);
        var steps = Steps.Lookup(filters: """{"locations":["Nowhere"]}""", answer: Claims(("Never shown.", ["https://example.test/x"])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync(Query, CancellationToken.None);

        AssertNotEnoughData(answer);
        Assert.Empty(steps.Answer.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAggregateBelowTheSampleThresholdGivesNotEnoughDataAndTheAnswerStepIsNeverCalled()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedOfferAsync(db, "LangGraph Offer 1");
        await SeedOfferAsync(db, "LangGraph Offer 2");
        var steps = Steps.Aggregate("count_offers", answer: Claims(("There are 2 offers.", ["sql:1"])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync("How many offers?", CancellationToken.None);

        AssertNotEnoughData(answer);
        Assert.Empty(steps.Answer.Calls);
    }

    // ---- AC5: every claim dropped is NotEnoughData -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALookupWhoseClaimsAreAllDroppedGivesNotEnoughDataWithoutTheirText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedOfferAsync(db, "LangGraph Engineer Acme");
        var steps = Steps.Lookup(answer: Claims(
            ("Uncited lookup claim.", []),
            ("Fabricated lookup claim.", ["https://fabricated.example.test/1"])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync(Query, CancellationToken.None);

        AssertNotEnoughData(answer);
        Assert.DoesNotContain("lookup claim", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAggregateWhoseClaimsAreAllDroppedGivesNotEnoughDataWithNoTable()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        for (var i = 0; i < 3; i++)
        {
            await SeedOfferAsync(db, $"LangGraph Offer {i}");
        }

        var steps = Steps.Aggregate("count_offers", answer: Claims(
            ("Wrong aggregate claim with 99 offers.", ["sql:1"]),
            ("Unknown aggregate claim with 3 offers.", ["sql:7"])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps).AskAsync("How many offers?", CancellationToken.None);

        AssertNotEnoughData(answer);
        Assert.DoesNotContain("aggregate claim", answer.Text, StringComparison.Ordinal);
    }

    // ---- AC9: the answer step gets only retrieved offers, in reranked order, at most RerankTopN ---------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheAnswerStepReceivesOnlyRetrievedOffersInTheRerankedOrderCappedAtTopN()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedOfferAsync(db, "LangGraph Alpha");
        var b = await SeedOfferAsync(db, "LangGraph Bravo");
        var c = await SeedOfferAsync(db, "LangGraph Charlie");
        var rerank = JsonSerializer.Serialize(new { ids = new[] { c.Id, 987654321L, a.Id, b.Id } });
        var steps = Steps.Lookup(rerank: rerank, answer: Claims(("Charlie hires.", [c.Url])));
        await using var context = PostgresContainerFixture.NewContext(db);

        var answer = await NewService(context, steps, rerankTopN: 2).AskAsync(Query, CancellationToken.None);

        Assert.Equal(MarketAnswerStatus.Answered, answer.Status);
        var request = UserJson(Assert.Single(steps.Answer.Calls));
        var urls = request["offers"]!.AsArray().Select(o => (string)o!["url"]!).ToList();
        Assert.Equal([c.Url, a.Url], urls);
    }

    // ---- AC6: spans carry no content -------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoSpanFromALookupAndAnAggregateQuestionCarriesQuestionPromptAnswerOrOfferText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var questionCanary = TelemetryCanary.Create();
        var answerCanary = TelemetryCanary.Create();
        var offerCanary = TelemetryCanary.Create();
        var offers = new List<SeededOffer>();
        for (var i = 0; i < 3; i++)
        {
            // Embedded on the query's vector: the canary makes the question miss the full-text leg, never the vector one.
            offers.Add(await SeedOfferAsync(db, $"LangGraph Offer {i}", description: $"Synthetic description {offerCanary.Value} {i}", vector: Unit(0)));
        }

        var lookup = Steps.Lookup(answer: Claims(($"Offer zero is open {answerCanary.Value}.", [offers[0].Url])));
        var aggregate = Steps.Aggregate("count_offers", answer: Claims(($"There are 3 offers {answerCanary.Value}.", ["sql:1"])));
        var captured = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        MarketAnswer lookupAnswer, aggregateAnswer;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var embeddings = new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions).On(Query, Unit(0));
            lookupAnswer = await NewService(context, lookup, embeddings: embeddings).AskAsync($"{Query} {questionCanary.Value}", CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            aggregateAnswer = await NewService(context, aggregate).AskAsync($"How many {questionCanary.Value}", CancellationToken.None);
        }

        Assert.Equal(MarketAnswerStatus.Answered, lookupAnswer.Status);
        Assert.Equal(MarketAnswerStatus.Answered, aggregateAnswer.Status);
        var spans = captured.ToList();
        Assert.Contains(spans, s => s.OperationName == MarketQuestionService.SpanName);
        string[] canaries = [questionCanary.Value, answerCanary.Value, offerCanary.Value, .. AllPromptTexts()];
        foreach (var span in spans)
        {
            var values = new List<string?> { span.OperationName, span.DisplayName, span.StatusDescription };
            values.AddRange(span.TagObjects.Select(t => t.Value?.ToString()));
            values.AddRange(span.Events.SelectMany(e => e.Tags.Select(t => t.Value?.ToString()).Append(e.Name)));
            foreach (var value in values.OfType<string>())
            {
                Assert.All(canaries, canary => Assert.DoesNotContain(canary, value, StringComparison.Ordinal));
            }
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static string[] AllPromptTexts() =>
        [.. new[] { EmbeddedPrompts.MarketClassify, EmbeddedPrompts.MarketFilters, EmbeddedPrompts.MarketRerank, EmbeddedPrompts.MarketAnswer }
            .Select(EmbeddedPrompts.Text)];

    private static void AssertNotEnoughData(MarketAnswer answer)
    {
        Assert.Equal(MarketAnswerStatus.NotEnoughData, answer.Status);
        Assert.Equal(NotEnoughDataMarketQuestionService.NotEnoughDataText, answer.Text);
        Assert.Empty(answer.Citations);
        Assert.Empty(answer.SqlResults);
    }

    private static JsonNode UserJson(FakeChatCall call) =>
        JsonNode.Parse(call.Messages.Single(m => m.Role == ChatRole.User).Text)!;

    private static string Claims(params (string Text, string[] Citations)[] claims) =>
        JsonSerializer.Serialize(new { claims = claims.Select(c => new { text = c.Text, citations = c.Citations }) });

    private static float[] Unit(int axis)
    {
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[axis] = 1f;
        return vector;
    }

    private static MarketQuestionService NewService(
        OfferDbContext context, Steps steps, int rerankTopN = 8, ScriptedEmbeddingGenerator? embeddings = null)
    {
        var retriever = new HybridRetriever(
            context,
            embeddings ?? new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions),
            new LlmOptions { Embeddings = new LlmModelOptions { Model = Model } });
        return new MarketQuestionService(
            retriever,
            new MarketAggregates(context),
            new EmbeddedPromptProvider(),
            new MarketStepClients(steps.Classify, steps.Filters, steps.Rerank, steps.Answer),
            Options.Create(new MarketOptions { MinAggregateSampleSize = 3, RerankTopN = rerankTopN }),
            new FakeTimeProvider(FetchedAt));
    }

    /// <summary>One scripted fake chat client per market step.</summary>
    private sealed record Steps(ScriptedChatClient Classify, ScriptedChatClient Filters, ScriptedChatClient Rerank, ScriptedChatClient Answer)
    {
        public static Steps Lookup(string answer, string filters = "{}", string? rerank = null) => new(
            Always("""{"kind":"lookup"}"""),
            Always(filters),
            new ScriptedChatClient().Respond(user => ScriptedAnswer.Reply(rerank ?? EchoIds(user))),
            Always(answer));

        public static Steps Aggregate(string tool, string answer, string filters = "{}") => new(
            Always(JsonSerializer.Serialize(new { kind = "aggregate", tool })),
            Always(filters),
            Always("""{"ids":[]}"""),
            Always(answer));

        private static ScriptedChatClient Always(string reply) => new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(reply));

        /// <summary>A rerank answer that keeps the retriever's order.</summary>
        private static string EchoIds(string user) =>
            JsonSerializer.Serialize(new { ids = JsonNode.Parse(user)!["offers"]!.AsArray().Select(o => (long)o!["id"]!) });
    }

    /// <summary>The prompt provider without Langfuse: every name resolves to its embedded copy.</summary>
    private sealed class EmbeddedPromptProvider : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }

    private sealed record SeededOffer(long Id, string Url);

    /// <summary>Seeds a raw offer with a Succeeded extraction and its normalized offer, through EF; returns its id and URL.</summary>
    private static async Task<SeededOffer> SeedOfferAsync(
        string db, string title, string[]? locations = null, string? description = null, float[]? vector = null)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var payload = new JsonObject { ["content"] = description ?? $"Made-up offer for tests {title}." }.ToJsonString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", FetchedAt, payload, hash);
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var url = $"https://example.test/offers/{Guid.NewGuid():N}";
        var offer = new Offer(title, url, raw.Id) { Locations = locations ?? [] };
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, hash, ExtractionStatus.Succeeded, 1, null, null, FetchedAt));
        await context.SaveChangesAsync();
        if (vector is not null)
        {
            // The AddOfferSearchIndexes trigger fills the pgvector search column from this real[] vector.
            context.OfferEmbeddings.Add(new OfferEmbedding(offer.Id, Model, new string('a', 64), vector, FetchedAt));
            await context.SaveChangesAsync();
        }

        return new SeededOffer(offer.Id, url);
    }
}
