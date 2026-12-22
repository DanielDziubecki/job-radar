using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using JobRadar.Core.Grounding;
using JobRadar.Core.Llm;
using JobRadar.Core.Material;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace JobRadar.Api.Tests.Grounding;

/// <summary>
/// #139: MaterialRetriever picks the owner's material chunks that fit an offer by cosine similarity of their stored
/// vectors to one embedded query, against a real Postgres and a scripted fake embedding generator.
/// </summary>
public sealed class MaterialRetrieverTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Model = "fake/embed-a";
    private const string QueryMarker = "Fictional AI Engineer";
    private const int Dimensions = 16;
    private const double Tolerance = 1e-6;
    private static readonly DateTimeOffset At = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    // ---- AC1: the chunk mentioning the offer's skill ranks above unrelated chunks ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheChunkMentioningTheOffersRequiredSkillRanksAboveEveryUnrelatedChunk()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, requiredSkills: ["LangGraph", "Python"]);
        await SeedChunksAsync(db,
            Chunk(MaterialSourceKind.Material, 1, 0, "Fictional: knits wool scarves on weekends.", Unit(3)),
            Chunk(MaterialSourceKind.Material, 1, 1, "Built a fictional LangGraph agent for invoice triage.", Mix(0, 1, 0.2f)),
            Chunk(MaterialSourceKind.Material, 2, 0, "Fictional: runs a book club.", Unit(4)),
            Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional: played chess at school.", Mix(5, 0, 0.1f)));
        var generator = NewGenerator();
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, generator, db).RetrieveAsync(offerId);

        Assert.Equal(4, result.Count);
        Assert.Contains("LangGraph", result[0].Text, StringComparison.Ordinal);
        Assert.All(result.Skip(1), r => Assert.True(r.Score < result[0].Score));
    }

    // ---- AC2: limited to k, ordered by score, score is the cosine similarity ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ResultsAreLimitedToKAndOrderedByTheirCosineSimilarityToTheQuery()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        // Chunk i has vector (1, i + 1): its cosine to the query axis (1, 0) is 1 / sqrt(1 + (i + 1)²), strictly falling with i.
        var chunks = Enumerable.Range(0, 12)
            .Select(i => Chunk(MaterialSourceKind.Material, 10 + i, 0, $"Fictional material number {i}.", Mix(0, 1, i + 1)))
            .ToArray();
        await SeedChunksAsync(db, chunks);
        // One CV chunk scoring best keeps the CV rule out of this test.
        await SeedChunksAsync(db, Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV line.", Unit(0)));
        await using var context = PostgresContainerFixture.NewContext(db);

        var byDefault = await Retriever(context, NewGenerator(), db).RetrieveAsync(offerId);
        var three = await Retriever(context, NewGenerator(), db).RetrieveAsync(offerId, 3);

        Assert.Equal(8, byDefault.Count);
        Assert.Equal(3, three.Count);
        Assert.Equal(byDefault.OrderByDescending(r => r.Score).Select(r => r.ChunkId), byDefault.Select(r => r.ChunkId));
        Assert.Equal(three.OrderByDescending(r => r.Score).Select(r => r.ChunkId), three.Select(r => r.ChunkId));
        Assert.Equal(1.0, byDefault[0].Score, Tolerance);
        Assert.Equal("Fictional CV line.", byDefault[0].Text);
        for (var i = 0; i < 7; i++)
        {
            Assert.Equal($"Fictional material number {i}.", byDefault[i + 1].Text);
            Assert.Equal(1 / Math.Sqrt(1 + ((i + 1) * (i + 1))), byDefault[i + 1].Score, Tolerance);
        }

        Assert.Equal(["Fictional CV line.", "Fictional material number 0.", "Fictional material number 1."], three.Select(r => r.Text));
    }

    // ---- AC3: the best CV chunk replaces the lowest-scoring non-CV chunk ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheBestCvChunkReplacesTheLowestScoringOtherChunkWhenNoCvChunkIsInTheTopK()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        await SeedChunksAsync(db,
            Chunk(MaterialSourceKind.Material, 1, 0, "Fictional project A.", Mix(0, 1, 0.1f)),
            Chunk(MaterialSourceKind.Material, 1, 1, "Fictional project B.", Mix(0, 1, 0.2f)),
            Chunk(MaterialSourceKind.Material, 2, 0, "Fictional note C.", Mix(0, 1, 0.3f)),
            Chunk(MaterialSourceKind.Material, 2, 1, "Fictional note D.", Mix(0, 1, 0.4f)),
            Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV best.", Mix(0, 1, 2f)),
            Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 1, "Fictional CV worse.", Mix(0, 1, 3f)));
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, NewGenerator(), db).RetrieveAsync(offerId, 3);

        Assert.Equal(["Fictional project A.", "Fictional project B.", "Fictional CV best."], result.Select(r => r.Text));
        Assert.Equal(result.OrderByDescending(r => r.Score).Select(r => r.ChunkId), result.Select(r => r.ChunkId));
    }

    // ---- AC4: a CV chunk already in the top k means nothing is replaced -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhenACvChunkIsAlreadyInTheTopKTheResultIsExactlyTheTopKByScore()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        await SeedChunksAsync(db,
            Chunk(MaterialSourceKind.Material, 1, 0, "Fictional project A.", Mix(0, 1, 0.1f)),
            Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV second.", Mix(0, 1, 0.2f)),
            Chunk(MaterialSourceKind.Material, 2, 0, "Fictional note C.", Mix(0, 1, 0.3f)),
            Chunk(MaterialSourceKind.Material, 2, 1, "Fictional note D.", Mix(0, 1, 0.4f)),
            Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 1, "Fictional CV last.", Mix(0, 1, 3f)));
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, NewGenerator(), db).RetrieveAsync(offerId, 3);

        Assert.Equal(["Fictional project A.", "Fictional CV second.", "Fictional note C."], result.Select(r => r.Text));
    }

    // ---- AC5: no material for the current model gives an empty list without an embedding call ------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoMaterialIndexedItReturnsAnEmptyListWithoutAnEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        var generator = NewGenerator();
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, generator, db).RetrieveAsync(offerId);

        Assert.Empty(result);
        Assert.Empty(generator.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithOnlyChunksOfAnotherEmbeddingModelItReturnsAnEmptyListWithoutAnEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        await SeedChunksAsync(db, Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV line.", Unit(0), model: "fake/embed-other"));
        var generator = NewGenerator();
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, generator, db).RetrieveAsync(offerId);

        Assert.Empty(result);
        Assert.Empty(generator.Calls);
    }

    // ---- AC6: an unknown offer gives an empty list ---------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ForAnOfferIdWithNoOfferRowItReturnsAnEmptyList()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedChunksAsync(db, Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV line.", Unit(0)));
        var generator = NewGenerator();
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, generator, db).RetrieveAsync(987654);

        Assert.Empty(result);
        Assert.Empty(generator.Calls);
    }

    // ---- AC7: fields exactly as stored, one query with the title and every skill --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachResultCarriesTheStoredIdLabelAndTextAndTheQueryHasTheTitleAndEverySkill()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var guard = OpenGuard(db);
        var offerId = await SeedOfferAsync(db, requiredSkills: ["LangGraph", "Semantic Kernel"], description: "Fictional description: build agents.");
        long projectId;
        await using (var seed = PostgresContainerFixture.NewContext(db))
        {
            var project = await OwnerMaterialStore.SaveAsync(guard, seed, null, OwnerMaterialKind.Project, "Fictional invoice agent", "Fictional body.", At, CancellationToken.None);
            projectId = project!.Id;
        }

        var cv = Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 2, "Fictional CV: led a team.\n\nSecond paragraph.", Unit(0));
        var material = Chunk(MaterialSourceKind.Material, projectId, 0, "Fictional body.", Mix(0, 1, 1f));
        await SeedChunksAsync(db, cv, material);
        var generator = NewGenerator();
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Retriever(context, generator, db).RetrieveAsync(offerId);

        Assert.Equal(2, result.Count);
        Assert.Equal(cv.Id.ToString(CultureInfo.InvariantCulture), result[0].ChunkId);
        Assert.Equal("CV", result[0].SourceLabel);
        Assert.Equal(2, result[0].Ordinal);
        Assert.Equal(cv.Text, result[0].Text);
        Assert.Equal(1.0, result[0].Score, Tolerance);
        Assert.Equal(material.Id.ToString(CultureInfo.InvariantCulture), result[1].ChunkId);
        Assert.Equal("Project: Fictional invoice agent", result[1].SourceLabel);
        Assert.Equal(material.Text, result[1].Text);
        Assert.Equal(1 / Math.Sqrt(2), result[1].Score, Tolerance);
        var call = Assert.Single(generator.Calls);
        var input = Assert.Single(call.Inputs);
        Assert.Contains(QueryMarker, input, StringComparison.Ordinal);
        Assert.Contains("LangGraph", input, StringComparison.Ordinal);
        Assert.Contains("Semantic Kernel", input, StringComparison.Ordinal);
        Assert.Contains("Fictional description: build agents.", input, StringComparison.Ordinal);
    }

    // ---- AC8: a closed guard throws before any embedding call ---------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedItThrowsTheLockWithoutAnEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        await SeedChunksAsync(db, Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV line.", Unit(0)));
        var generator = NewGenerator();
        var guard = Guard(db, FixedEnvironmentVariables.Production(), PrivateDataTestSettings.Open());
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new MaterialRetriever(context, generator, Options(Model), guard);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(() => retriever.RetrieveAsync(offerId));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Empty(generator.Calls);
    }

    // ---- AC9: a blank embedding model throws before any embedding call ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithABlankEmbeddingModelItThrowsNotConfiguredWithoutAnEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        await SeedChunksAsync(db, Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, 0, "Fictional CV line.", Unit(0)));
        var generator = NewGenerator();
        await using var context = PostgresContainerFixture.NewContext(db);
        var retriever = new MaterialRetriever(context, generator, Options(" "), OpenGuard(db));

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => retriever.RetrieveAsync(offerId));

        Assert.Equal(LlmOptions.EmbeddingModelSetting, error.Setting);
        Assert.Empty(generator.Calls);
    }

    // ---- AC10: the registration ----------------------------------------------------------------------------------

    [Fact]
    public void AddJobRadarMaterialRetrieverRegistersOneScopedMaterialRetriever()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:JobRadar"] = "Host=localhost;Database=material_retriever_resolution_unused",
                ["Llm:Embeddings:Model"] = Model,
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddLogging();
        services.AddJobRadarDatabase();
        services.AddJobRadarLlm(configuration);
        services.AddJobRadarPrivateDataGuard();
        services.AddJobRadarMaterialRetriever();
        services.AddJobRadarMaterialRetriever();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        var retriever = scope.ServiceProvider.GetRequiredService<IMaterialRetriever>();

        Assert.IsType<MaterialRetriever>(retriever);
        Assert.Single(services, d => d.ServiceType == typeof(IMaterialRetriever));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static MaterialRetriever Retriever(OfferDbContext context, ScriptedEmbeddingGenerator generator, string db) =>
        new(context, generator, Options(Model), OpenGuard(db));

    private static ScriptedEmbeddingGenerator NewGenerator() => new ScriptedEmbeddingGenerator(Dimensions).On(QueryMarker, Unit(0));

    private static LlmOptions Options(string model) => new() { Embeddings = new LlmModelOptions { Model = model } };

    /// <summary>Railway staging with private data opted in: the guard is open.</summary>
    private static PrivateDataGuard OpenGuard(string db) =>
        Guard(db, FixedEnvironmentVariables.Staging(), PrivateDataTestSettings.Open());

    private static PrivateDataGuard Guard(string db, IEnvironmentVariableReader environment, Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:JobRadar"] = db;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new PrivateDataGuard(environment, configuration, new NamedHostEnvironment(Environments.Production));
    }

    private static float[] Unit(int axis)
    {
        var vector = new float[Dimensions];
        vector[axis] = 1f;
        return vector;
    }

    /// <summary>The vector (1 on <paramref name="main"/>, <paramref name="weight"/> on <paramref name="other"/>).</summary>
    private static float[] Mix(int main, int other, float weight)
    {
        var vector = Unit(main);
        vector[other] = weight;
        return vector;
    }

    private static MaterialChunk Chunk(MaterialSourceKind kind, long sourceId, int ordinal, string text, float[] vector, string model = Model) =>
        new(kind, sourceId, ordinal, text, new string('a', 64), model, vector, At);

    private static async Task SeedChunksAsync(string db, params MaterialChunk[] chunks)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.MaterialChunks.AddRange(chunks);
        await context.SaveChangesAsync();
    }

    private static async Task<long> SeedOfferAsync(string db, string[]? requiredSkills = null, string description = "Fictional offer description.")
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var payload = new JsonObject { ["content"] = description }.ToJsonString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", At, payload, hash);
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var offer = new Offer(QueryMarker, $"https://example.test/offers/{Guid.NewGuid():N}", raw.Id)
        {
            RequiredSkills = requiredSkills ?? ["LangGraph"],
        };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        return offer.Id;
    }
}
