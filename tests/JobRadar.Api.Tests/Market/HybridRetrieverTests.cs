using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using JobRadar.Core.Llm;
using JobRadar.Core.Market;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Api.Tests.Market;

/// <summary>
/// #127: the hybrid retriever (pgvector leg + full-text leg, metadata filters in SQL, RRF fusion) against a real
/// Postgres database, with scripted fake query embeddings at the search column's dimension.
/// </summary>
public sealed class HybridRetrieverTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Query = "LangGraph";
    private const string Model = "fake/embed";
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);

    // ---- AC1: only offers passing every set filter are returned --------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("none")]
    [InlineData("date-range")]
    [InlineData("date-from")]
    [InlineData("date-to")]
    [InlineData("salary")]
    [InlineData("location")]
    [InlineData("contract")]
    [InlineData("seniority")]
    [InlineData("salary-with-contract")]
    [InlineData("all-combined")]
    public async Task OnlyOffersPassingEverySetFilterAreReturned(string variant)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offers = await SeedFilterFixtureAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, FiltersFor(variant), 20, CancellationToken.None);

        var expected = ExpectedLabels(variant).Select(label => offers[label]).Order();
        Assert.Equal(expected, result.Select(r => r.OfferId).Order());
    }

    // ---- AC4: salary is an EXISTS predicate, never a join ---------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferWithoutSalaryRangesIsReturnedWhenNoSalaryFilterIsSet()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var noSalary = await SeedOfferAsync(db, "LangGraph NoSalary", vector: Unit(0));
        await SeedOfferAsync(db, "LangGraph Paid", vector: Unit(0), salaryRanges: [new SalaryRange("B2B", 220m, 260m, "PLN", SalaryPeriod.Hour)]);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Contains(noSalary, result.Select(r => r.OfferId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMultiRangeOfferAppearsExactlyOnceUnderASalaryFilterEveryRangePasses()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var multi = await SeedOfferAsync(db, "LangGraph Multi", vector: Unit(0), salaryRanges:
        [
            new SalaryRange("B2B", 220m, 260m, "PLN", SalaryPeriod.Hour),
            new SalaryRange("B2B", 230m, 280m, "PLN", SalaryPeriod.Hour),
        ]);
        var single = await SeedOfferAsync(db, "LangGraph Single", vector: Unit(0), salaryRanges:
        [
            new SalaryRange("B2B", 210m, 240m, "PLN", SalaryPeriod.Hour),
        ]);
        await SeedOfferAsync(db, "LangGraph NoSalary", vector: Unit(0));
        await using var context = PostgresContainerFixture.NewContext(db);
        // K=2 with the multi-range offer first in both legs: a salary join that let duplicate rows
        // consume leg slots before the cutoff would drop the second qualifying offer.
        var retriever = new HybridRetriever(context, NewGenerator(), Options(), topKPerLeg: 2);

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(salaryFloor: new SalaryFloor(200m, "PLN", SalaryPeriod.Hour)), 20, CancellationToken.None);

        var ids = result.Select(r => r.OfferId).ToList();
        Assert.Equal([multi, single], ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    // ---- AC7: zero matches is an empty list ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FiltersNoOfferPassesReturnAnEmptyList()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0), locations: ["Warszawa"]);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(locations: ["Nowhere"]), 20, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEmptyArchiveReturnsAnEmptyList()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Empty(result);
    }

    // ---- AC2: a vector-only match is returned ----------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferMatchedOnlyByVectorIsReturned()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var vectorOnly = await SeedOfferAsync(db, "Backend Developer", vector: Unit(0));
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Contains(vectorOnly, result.Select(r => r.OfferId));
    }

    // ---- AC3: text-only matches survive without an embedding or outside the vector top K ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TextOnlyOffersAreReturnedEvenWithoutAnEmbeddingOrOutsideTheVectorTopK()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedOfferAsync(db, "Vector Neighbor", vector: Unit(0));
        await SeedOfferAsync(db, "Vector Second", vector: Sum(Unit(0), Scaled(Unit(1), 0.1f)));
        var noEmbedding = await SeedOfferAsync(db, "LangGraph Engineer");
        var orthogonal = await SeedOfferAsync(db, "LangGraph Specialist", vector: Unit(1));
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options(), topKPerLeg: 2);

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        var ids = result.Select(r => r.OfferId).ToList();
        Assert.Contains(noEmbedding, ids);
        Assert.Contains(orthogonal, ids);
    }

    // ---- AC5: RRF puts a both-legs offer first; equal scores sort by id ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferMatchedByBothLegsOutranksSingleLegOffersAndEqualScoresSortById()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // The text-first offer is seeded first so it has the lower id: text rank 1 (the term sits in the
        // title, weight A) and no embedding row at all, a true single-leg candidate. The equal-score tie
        // must be broken by id, not by which leg happened to be fused first.
        var textFirst = await SeedOfferAsync(db, "LangGraph Text Only");
        // The vector-only offer: vector rank 1, no text match, the higher id of the tied pair.
        var vectorFirst = await SeedOfferAsync(db, "Vector Only Developer", vector: Unit(0));
        // The shared offer: vector rank 2 (slightly off the query), text rank 2 (the term sits in skills, weight C).
        var shared = await SeedOfferAsync(db, "Shared Engineer", vector: Sum(Unit(0), Scaled(Unit(1), 0.1f)), requiredSkills: [Query]);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Equal([shared, textFirst, vectorFirst], result.Select(r => r.OfferId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MathematicallyEqualFusedScoresFromDifferentRankPairsSortByAscendingId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // Text ranks 1-38: the term in the title (weight A), tied and ordered by ascending id.
        for (var i = 0; i < 38; i++)
        {
            await SeedOfferAsync(db, $"LangGraph Title Filler {i}");
        }

        // Text ranks 40-49: the term only in skills (weight C), below every title match.
        for (var i = 0; i < 10; i++)
        {
            await SeedOfferAsync(db, $"Backend Skills Filler {i}", requiredSkills: [Query]);
        }

        // The lower-id offer: vector rank 30 (distance index 29) and text rank 50 (last of the skills tie).
        var lowId = await SeedOfferAsync(db, "Backend Developer Low Id", vector: AtDistanceIndex(29), requiredSkills: [Query]);
        // The higher-id offer: vector rank 39 (distance index 38) and text rank 39 (last of the title tie).
        var highId = await SeedOfferAsync(db, "LangGraph High Id", vector: AtDistanceIndex(38));
        // 48 more embedded offers fill the vector leg's other ranks; none matches the text query.
        for (var i = 0; i < 50; i++)
        {
            if (i is 29 or 38)
            {
                continue;
            }

            await SeedOfferAsync(db, $"Backend Vector Filler {i}", vector: AtDistanceIndex(i));
        }

        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        // The two offers' fused scores are exactly equal: 1/90 + 1/110 = 2/99 = 1/99 + 1/99.
        // Double addition rounds the (30, 50) pair lower, so only an exact comparison keeps the lower id first.
        Assert.Equal([lowId, highId], result.Take(2).Select(r => r.OfferId));
    }

    // ---- AC9: only the pinned model's embeddings take part in the vector leg ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferEmbeddedUnderAnotherModelIsNotReturned()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var otherModel = await SeedOfferAsync(db, "Backend Developer", vector: Unit(0), model: "fake/other-model");
        var current = await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0));
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        var ids = result.Select(r => r.OfferId).ToList();
        Assert.DoesNotContain(otherModel, ids);
        Assert.Contains(current, ids);
    }

    // ---- AC6: a small K keeps the lowest ids of a tied leg, deterministically ---------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithSmallKOnlyTheLowestIdsOfIdenticalEmbeddingsSurviveTheVectorLeg()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var ids = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await SeedOfferAsync(db, $"Backend Developer {i}", vector: Unit(0)));
        }

        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options(), topKPerLeg: 3);

        var first = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);
        var second = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Equal(ids.Take(3), first.Select(r => r.OfferId));
        Assert.Equal(first, second);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithSmallKOnlyTheLowestIdsOfIdenticalTextSurviveTheTextLeg()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var ids = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await SeedOfferAsync(db, "LangGraph Developer"));
        }

        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options(), topKPerLeg: 3);

        var first = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);
        var second = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Equal(ids.Take(3), first.Select(r => r.OfferId));
        Assert.Equal(first, second);
    }

    // ---- AC11: the limit takes the first N of the full fused order --------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LimitNReturnsTheFirstNOfTheFullFusedOrder()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        for (var i = 0; i < 5; i++)
        {
            await SeedOfferAsync(db, "LangGraph Developer", vector: Sum(Unit(0), Scaled(Unit(1), i * 0.25f)));
        }

        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var full = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);
        var limited = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 2, CancellationToken.None);

        Assert.Equal(5, full.Count);
        Assert.Equal(full.Take(2), limited);
    }

    // ---- AC8: the candidate carries the offer's fields and a bounded snippet ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateCarriesTheSeededIdUrlTitleAndCompany()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var url = "https://example.test/offers/fields";
        var id = await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0), company: "Fictional Corp", url: url);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        var candidate = Assert.Single(result);
        Assert.Equal(id, candidate.OfferId);
        Assert.Equal(url, candidate.Url);
        Assert.Equal("LangGraph Engineer", candidate.Title);
        Assert.Equal("Fictional Corp", candidate.Company);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CandidateCompanyIsNullWhenTheOfferHasNone()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0));
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Null(Assert.Single(result).Company);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SnippetIsTheStartOfTheCollapsedDescriptionCutTo300Characters()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var content = "Alpha   beta\n\tgamma " + string.Join(' ', Enumerable.Repeat("word", 100));
        var payload = new JsonObject { ["content"] = content }.ToJsonString();
        await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0), payload: payload);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        var collapsed = Regex.Replace(content, @"\s+", " ").Trim();
        var snippet = Assert.Single(result).Snippet;
        Assert.Equal(collapsed[..300], snippet);
        Assert.Equal(300, snippet.Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SnippetNeverSplitsASurrogatePair()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // The emoji's high surrogate lands at index 299, so a 300-character cut would split the pair.
        var content = new string('x', 299) + "\U0001F600" + "tail";
        var payload = new JsonObject { ["content"] = content }.ToJsonString();
        await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0), payload: payload);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Equal(new string('x', 299), Assert.Single(result).Snippet);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEmptyDescriptionGivesAnEmptySnippet()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var payload = new JsonObject { ["content"] = string.Empty }.ToJsonString();
        await SeedOfferAsync(db, "LangGraph Engineer", vector: Unit(0), payload: payload);
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new HybridRetriever(context, NewGenerator(), Options());

        var result = await retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None);

        Assert.Equal(string.Empty, Assert.Single(result).Snippet);
    }

    // ---- AC10: a blank embedding model fails before any embedding call ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABlankEmbeddingModelThrowsBeforeAnyEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(db);
        var generator = new ScriptedEmbeddingGenerator();
        var retriever = new HybridRetriever(context, generator, new LlmOptions { Embeddings = new LlmModelOptions { Model = " " } });

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(
            () => retriever.RetrieveAsync(Query, new OfferSearchFilters(), 20, CancellationToken.None));

        Assert.Equal(LlmOptions.EmbeddingModelSetting, error.Setting);
        Assert.Empty(generator.Calls);
    }

    // ---- AC12: the registration resolves without AddJobRadarLlm ------------------------------------------------

    [Fact]
    public void AddJobRadarHybridRetrieverResolvesWithoutAddJobRadarLlm()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:JobRadar"] = "Host=localhost;Database=hybrid_retriever_resolution_unused",
            })
            .Build());
        services.AddJobRadarDatabase();
        services.AddSingleton(Options());
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ScriptedEmbeddingGenerator());
        services.AddJobRadarHybridRetriever();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        var retriever = scope.ServiceProvider.GetRequiredService<IHybridRetriever>();

        Assert.IsType<HybridRetriever>(retriever);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private static ScriptedEmbeddingGenerator NewGenerator() => new ScriptedEmbeddingGenerator().On(Query, Unit(0));

    private static LlmOptions Options(string? model = Model) => new() { Embeddings = new LlmModelOptions { Model = model } };

    private static float[] Unit(int axis)
    {
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[axis] = 1f;
        return vector;
    }

    private static float[] Scaled(float[] vector, float factor) => vector.Select(x => x * factor).ToArray();

    private static float[] Sum(float[] a, float[] b) => a.Zip(b, (x, y) => x + y).ToArray();

    /// <summary>A vector whose cosine distance to the query grows strictly with the index, fixing its vector-leg rank.</summary>
    private static float[] AtDistanceIndex(int index) => Sum(Unit(0), Scaled(Unit(1), index * 0.01f));

    /// <summary>
    /// Five offers that all match the query by both legs but differ in every filtered field. Offer E's only range
    /// clearing 200 PLN/h belongs to UoP while its B2B rate stays below it (the spec critique's fixture).
    /// </summary>
    private static async Task<Dictionary<string, long>> SeedFilterFixtureAsync(string db)
    {
        var a = await SeedOfferAsync(db, "LangGraph Engineer A", vector: Unit(0), postedDate: new DateOnly(2026, 12, 1),
            locations: ["Warszawa"], contractTypes: ["B2B"], seniority: "senior",
            salaryRanges: [new SalaryRange("B2B", 150m, 180m, "PLN", SalaryPeriod.Hour)]);
        var b = await SeedOfferAsync(db, "LangGraph Engineer B", vector: Unit(0), postedDate: new DateOnly(2026, 12, 10),
            locations: ["Kraków"], contractTypes: ["B2B", "UoP"], seniority: "mid",
            salaryRanges: [new SalaryRange("B2B", 220m, 260m, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 20000m, 26000m, "PLN", SalaryPeriod.Month)]);
        var c = await SeedOfferAsync(db, "LangGraph Engineer C", vector: Unit(0), postedDate: null,
            locations: ["Warszawa", "Remote"], contractTypes: ["UoP"], seniority: "senior");
        var d = await SeedOfferAsync(db, "LangGraph Engineer D", vector: Unit(0), postedDate: new DateOnly(2026, 12, 20),
            locations: ["Gdańsk"], contractTypes: ["UoP"], seniority: "junior",
            salaryRanges: [new SalaryRange("UoP", 30000m, 35000m, "PLN", SalaryPeriod.Month)]);
        var e = await SeedOfferAsync(db, "LangGraph Engineer E", vector: Unit(0), postedDate: new DateOnly(2026, 12, 12),
            locations: ["Warszawa"], contractTypes: ["B2B", "UoP"], seniority: "mid",
            salaryRanges: [new SalaryRange("B2B", 150m, 180m, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 250m, 300m, "PLN", SalaryPeriod.Hour)]);
        return new Dictionary<string, long> { ["a"] = a, ["b"] = b, ["c"] = c, ["d"] = d, ["e"] = e };
    }

    private static OfferSearchFilters FiltersFor(string variant) => variant switch
    {
        "none" => new OfferSearchFilters(),
        "date-range" => new OfferSearchFilters(postedFrom: new DateOnly(2026, 12, 5), postedTo: new DateOnly(2026, 12, 15)),
        "date-from" => new OfferSearchFilters(postedFrom: new DateOnly(2026, 12, 15)),
        "date-to" => new OfferSearchFilters(postedTo: new DateOnly(2026, 12, 10)),
        "salary" => new OfferSearchFilters(salaryFloor: new SalaryFloor(200m, "PLN", SalaryPeriod.Hour)),
        "location" => new OfferSearchFilters(locations: ["warszawa"]),
        "contract" => new OfferSearchFilters(contractTypes: ["b2b"]),
        "seniority" => new OfferSearchFilters(seniorities: ["SENIOR"]),
        "salary-with-contract" => new OfferSearchFilters(salaryFloor: new SalaryFloor(200m, "PLN", SalaryPeriod.Hour), contractTypes: ["B2B"]),
        "all-combined" => new OfferSearchFilters(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 15), new SalaryFloor(200m, "PLN", SalaryPeriod.Hour), ["kraków"], ["B2B"], ["mid"]),
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown filter variant."),
    };

    private static string[] ExpectedLabels(string variant) => variant switch
    {
        "none" => ["a", "b", "c", "d", "e"],
        "date-range" => ["b", "e"],
        "date-from" => ["d"],
        "date-to" => ["a", "b"],
        "salary" => ["b", "e"],
        "location" => ["a", "c", "e"],
        "contract" => ["a", "b", "e"],
        "seniority" => ["a", "c"],
        "salary-with-contract" => ["b"],
        "all-combined" => ["b"],
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown filter variant."),
    };

    /// <summary>Seeds a raw offer, its normalized offer and (optionally) an embedding row, through EF; returns the offer id.</summary>
    private static async Task<long> SeedOfferAsync(
        string db,
        string title,
        float[]? vector = null,
        string? company = null,
        string[]? locations = null,
        string[]? contractTypes = null,
        string? seniority = null,
        DateOnly? postedDate = null,
        SalaryRange[]? salaryRanges = null,
        string[]? requiredSkills = null,
        string? payload = null,
        string? url = null,
        string model = Model)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        payload ??= new JsonObject { ["content"] = $"Made-up offer for tests {title}." }.ToJsonString();
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", FetchedAt, payload, Hash(payload));
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var offer = new Offer(title, url ?? $"https://example.test/offers/{Guid.NewGuid():N}", raw.Id)
        {
            Company = company,
            Locations = locations ?? [],
            ContractTypes = contractTypes ?? [],
            Seniority = seniority,
            PostedDate = postedDate,
            SalaryRanges = salaryRanges ?? [],
            RequiredSkills = requiredSkills ?? [],
        };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        if (vector is not null)
        {
            // The AddOfferSearchIndexes trigger fills the pgvector search column from this real[] vector.
            context.OfferEmbeddings.Add(new OfferEmbedding(offer.Id, model, new string('a', 64), vector, FetchedAt));
            await context.SaveChangesAsync();
        }

        return offer.Id;
    }

    private static string Hash(string payload) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
}
