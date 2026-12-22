using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Grounding;
using JobRadar.Core.Llm;
using JobRadar.Core.Material;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace JobRadar.Api.Tests.Grounding;

/// <summary>
/// #137 AC4–AC11: MaterialIndexer chunks and embeds the stored CV and owner material into material_chunks, against a
/// real Postgres and a fake embedding generator. Only changed sources are embedded again, deleted sources lose their
/// chunks, a model change re-embeds everything, every call is marked as profile data, and a closed guard or a blank
/// model stops it before any database command or embedding call.
/// </summary>
public sealed class MaterialIndexerTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Model = "fake/embed-a";
    private static readonly DateTimeOffset T1 = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    private static readonly string CvText =
        "Fictional Anna Nowak, senior .NET engineer.\n\n"
        + "Led a fictional payments team of five for two years.\n\n"
        + string.Join(' ', Enumerable.Range(0, 120).Select(i => $"cvword{i:D4}"));

    private const string ProjectBody = "Fictional project: moved a monolith to event-driven services.\n\nCut fictional latency by 40%.";
    private const string NoteBody = "Fictional note: mentors two juniors and speaks at a local meetup.";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IndexingAFictionalCvAndTwoItemsStoresEachSourcesChunksWithTheirVectors()
    {
        var (db, guard) = await SeededAsync();
        var generator = new FakeEmbeddingGenerator();
        var (project, note) = await MaterialIdsAsync(db, guard);

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await new MaterialIndexer(context, guard, generator, Options(Model)).IndexAsync(CancellationToken.None);
        }

        var rows = await RowsAsync(db);
        var expected = SourceChunker.Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, CvText)
            .Concat(SourceChunker.Chunk(MaterialSourceKind.Material, project, ProjectBody))
            .Concat(SourceChunker.Chunk(MaterialSourceKind.Material, note, NoteBody))
            .ToList();
        Assert.True(SourceChunker.Chunk(MaterialSourceKind.Cv, OwnerCv.SingletonId, CvText).Count > 1);
        Assert.Equal(
            expected.Select(c => (c.SourceKind, c.SourceId, c.Ordinal, c.Text, c.TextHash)).OrderBy(c => c.SourceKind).ThenBy(c => c.SourceId).ThenBy(c => c.Ordinal),
            rows.Select(r => (r.SourceKind, r.SourceId, r.Ordinal, r.Text, r.TextHash)).OrderBy(c => c.SourceKind).ThenBy(c => c.SourceId).ThenBy(c => c.Ordinal));
        Assert.All(rows, r => Assert.Equal(Model, r.Model));
        var vectors = await VectorsByTextAsync(generator);
        Assert.All(rows, r => Assert.Equal(vectors[r.Text], r.Vector));
        Assert.Equal(expected.Select(c => c.Text).Order(), generator.Calls.SelectMany(c => c.Inputs).Order());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunningAgainWithNothingChangedMakesNoEmbeddingCallAndKeepsEveryRow()
    {
        var (db, guard) = await SeededAsync();
        await IndexAsync(db, guard, new FakeEmbeddingGenerator(), Model);
        var before = await RowSnapshotAsync(db);
        Assert.NotEmpty(before);
        var generator = new FakeEmbeddingGenerator();

        await IndexAsync(db, guard, generator, Model);

        Assert.Empty(generator.Calls);
        Assert.Equal(before, await RowSnapshotAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EditingOneItemReEmbedsOnlyThatItemsNewChunks()
    {
        var (db, guard) = await SeededAsync();
        var (project, note) = await MaterialIdsAsync(db, guard);
        await IndexAsync(db, guard, new FakeEmbeddingGenerator(), Model);
        var before = await RowSnapshotAsync(db);
        const string newBody = "Fictional project, edited: rebuilt the fictional search service.\n\nShipped it in three months.";
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.NotNull(await OwnerMaterialStore.SaveAsync(guard, context, project, OwnerMaterialKind.Project, "Fictional project", newBody, T1.AddHours(1), CancellationToken.None));
        }

        var generator = new FakeEmbeddingGenerator();
        await IndexAsync(db, guard, generator, Model);

        var newChunks = SourceChunker.Chunk(MaterialSourceKind.Material, project, newBody);
        Assert.Equal(newChunks.Select(c => c.Text), generator.Calls.SelectMany(c => c.Inputs));
        var rows = await RowsAsync(db);
        Assert.Equal(
            newChunks.Select(c => (c.Ordinal, c.Text, c.TextHash)),
            rows.Where(r => r.SourceKind == MaterialSourceKind.Material && r.SourceId == project).OrderBy(r => r.Ordinal).Select(r => (r.Ordinal, r.Text, r.TextHash)));
        Assert.Equal(
            before.Where(r => !IsSource(r, MaterialSourceKind.Material, project)),
            (await RowSnapshotAsync(db)).Where(r => !IsSource(r, MaterialSourceKind.Material, project)));
        Assert.Contains(before, r => IsSource(r, MaterialSourceKind.Material, note));
        Assert.Contains(before, r => IsSource(r, MaterialSourceKind.Cv, OwnerCv.SingletonId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletingOneItemRemovesItsChunksWithoutAnEmbeddingCall()
    {
        var (db, guard) = await SeededAsync();
        var (project, _) = await MaterialIdsAsync(db, guard);
        await IndexAsync(db, guard, new FakeEmbeddingGenerator(), Model);
        var before = await RowSnapshotAsync(db);
        Assert.Contains(before, r => IsSource(r, MaterialSourceKind.Material, project));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.True(await OwnerMaterialStore.DeleteAsync(guard, context, project, CancellationToken.None));
        }

        var generator = new FakeEmbeddingGenerator();
        await IndexAsync(db, guard, generator, Model);

        Assert.Empty(generator.Calls);
        Assert.DoesNotContain(await RowsAsync(db), r => r.SourceKind == MaterialSourceKind.Material && r.SourceId == project);
        Assert.Equal(before.Where(r => !IsSource(r, MaterialSourceKind.Material, project)), await RowSnapshotAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingTheEmbeddingModelReEmbedsEverySourceWithTheNewModel()
    {
        var (db, guard) = await SeededAsync();
        await IndexAsync(db, guard, new FakeEmbeddingGenerator(), Model);
        var countBefore = (await RowsAsync(db)).Count;
        Assert.True(countBefore > 3);
        var generator = new FakeEmbeddingGenerator();

        await IndexAsync(db, guard, generator, "fake/embed-b");

        var rows = await RowsAsync(db);
        Assert.Equal(countBefore, rows.Count);
        Assert.All(rows, r => Assert.Equal("fake/embed-b", r.Model));
        Assert.Equal(rows.Select(r => r.Text).Order(), generator.Calls.SelectMany(c => c.Inputs).Order());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EveryEmbeddingCallCarriesTheProfileDataMarker()
    {
        var (db, guard) = await SeededAsync();
        var (project, _) = await MaterialIdsAsync(db, guard);
        var first = new FakeEmbeddingGenerator();
        await IndexAsync(db, guard, first, Model);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await OwnerMaterialStore.SaveAsync(guard, context, project, OwnerMaterialKind.Project, "Fictional project", "Fictional edited body.", T1.AddHours(1), CancellationToken.None);
        }

        var second = new FakeEmbeddingGenerator();
        await IndexAsync(db, guard, second, Model);

        var calls = first.Calls.Concat(second.Calls).ToList();
        Assert.NotEmpty(first.Calls);
        Assert.NotEmpty(second.Calls);
        Assert.All(calls, call => Assert.True(call.ProfileData));
        Assert.All(calls, call => Assert.True(((Microsoft.Extensions.AI.EmbeddingGenerationOptions?)call.Options).CarriesProfileData()));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvThatIsGoneOrBlankLosesItsChunksWithoutAnEmbeddingCall()
    {
        var (db, guard) = await SeededAsync();
        await IndexAsync(db, guard, new FakeEmbeddingGenerator(), Model);
        Assert.Contains(await RowsAsync(db), r => r.SourceKind == MaterialSourceKind.Cv);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await OwnerCvStore.SaveAsync(context, guard, CvFixtures.Docx(" "), "fictional-cv.docx", CvContentType.Docx, "  \n\n ", T1.AddHours(1), CancellationToken.None);
        }

        var blank = new FakeEmbeddingGenerator();
        await IndexAsync(db, guard, blank, Model);

        Assert.Empty(blank.Calls);
        Assert.DoesNotContain(await RowsAsync(db), r => r.SourceKind == MaterialSourceKind.Cv);

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await OwnerCvStore.SaveAsync(context, guard, CvFixtures.Docx(CvText), "fictional-cv.docx", CvContentType.Docx, CvText, T1.AddHours(2), CancellationToken.None);
        }

        await IndexAsync(db, guard, new FakeEmbeddingGenerator(), Model);
        Assert.Contains(await RowsAsync(db), r => r.SourceKind == MaterialSourceKind.Cv);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await context.OwnerCvs.ExecuteDeleteAsync();
        }

        var gone = new FakeEmbeddingGenerator();
        await IndexAsync(db, guard, gone, Model);

        Assert.Empty(gone.Calls);
        Assert.DoesNotContain(await RowsAsync(db), r => r.SourceKind == MaterialSourceKind.Cv);
        Assert.Contains(await RowsAsync(db), r => r.SourceKind == MaterialSourceKind.Material);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedIndexingThrowsTheLockBeforeAnyCommandOrEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        await using var context = Context(db, commands);
        var guard = Guard(db, new NamedHostEnvironment(Environments.Production), FixedEnvironmentVariables.Production());
        var generator = new FakeEmbeddingGenerator();

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(
            () => new MaterialIndexer(context, guard, generator, Options(Model)).IndexAsync(CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Equal(0, commands.Count);
        Assert.Empty(generator.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithABlankEmbeddingModelIndexingThrowsNotConfiguredBeforeAnyCommandOrEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        await using var context = Context(db, commands);
        var guard = LocalGuard(db);
        var generator = new FakeEmbeddingGenerator();

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(
            () => new MaterialIndexer(context, guard, generator, Options(" ")).IndexAsync(CancellationToken.None));

        Assert.Equal(LlmOptions.EmbeddingModelSetting, error.Setting);
        Assert.Equal(0, commands.Count);
        Assert.Empty(generator.Calls);
    }

    private async Task<(string Db, PrivateDataGuard Guard)> SeededAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var guard = LocalGuard(db);
        Assert.Equal(PrivateDataMode.LocalDevelopment, guard.Evaluate().Mode);
        await using var context = PostgresContainerFixture.NewContext(db);
        await OwnerCvStore.SaveAsync(context, guard, CvFixtures.Docx(CvText), "fictional-cv.docx", CvContentType.Docx, CvText, T1, CancellationToken.None);
        await OwnerMaterialStore.SaveAsync(guard, context, null, OwnerMaterialKind.Project, "Fictional project", ProjectBody, T1, CancellationToken.None);
        await OwnerMaterialStore.SaveAsync(guard, context, null, OwnerMaterialKind.Note, "Fictional note", NoteBody, T1, CancellationToken.None);
        return (db, guard);
    }

    private static async Task<(long Project, long Note)> MaterialIdsAsync(string db, PrivateDataGuard guard)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var items = await OwnerMaterialStore.ListAsync(guard, context, CancellationToken.None);
        return (items.Single(i => i.Kind == OwnerMaterialKind.Project).Id, items.Single(i => i.Kind == OwnerMaterialKind.Note).Id);
    }

    private static async Task IndexAsync(string db, PrivateDataGuard guard, FakeEmbeddingGenerator generator, string model)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        await new MaterialIndexer(context, guard, generator, Options(model)).IndexAsync(CancellationToken.None);
    }

    private static async Task<List<MaterialChunk>> RowsAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await context.MaterialChunks.AsNoTracking().OrderBy(c => c.Id).ToListAsync();
    }

    private static async Task<List<string>> RowSnapshotAsync(string db) =>
        (await RowsAsync(db))
            .Select(r => $"{r.Id}|{r.SourceKind}|{r.SourceId}|{r.Ordinal}|{r.TextHash}|{r.Model}|{string.Join(',', r.Vector)}|{r.EmbeddedAt.UtcTicks}")
            .ToList();

    private static bool IsSource(string snapshotRow, MaterialSourceKind kind, long id) =>
        snapshotRow.Split('|') is var parts && parts[1] == kind.ToString() && parts[2] == id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The vector the fake returns for each text, by asking it again: it is a pure function of the text.</summary>
    private static async Task<Dictionary<string, float[]>> VectorsByTextAsync(FakeEmbeddingGenerator used)
    {
        var texts = used.Calls.SelectMany(c => c.Inputs).Distinct().ToList();
        var generated = await new FakeEmbeddingGenerator().GenerateAsync(texts);
        return texts.Zip(generated, (text, embedding) => (text, embedding.Vector.ToArray())).ToDictionary(p => p.text, p => p.Item2);
    }

    private static LlmOptions Options(string model) => new() { Embeddings = new LlmModelOptions { Model = model } };

    private static PrivateDataGuard LocalGuard(string db) =>
        Guard(db, new NamedHostEnvironment(Environments.Development), new FixedEnvironmentVariables());

    private static PrivateDataGuard Guard(string connectionString, IHostEnvironment host, IEnvironmentVariableReader environment)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:JobRadar"] = connectionString })
            .Build();
        return new PrivateDataGuard(environment, configuration, host);
    }

    private static OfferDbContext Context(string connectionString, CountingCommandInterceptor commands) =>
        new(new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql(connectionString).AddInterceptors(commands).Options);
}
