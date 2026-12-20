using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobRadar.Api.Tests.Storage;

/// <summary>
/// #126: the search indexes of AddOfferSearchIndexes, exercised through the index-forced SQL the hybrid
/// retriever will use and through OfferDbContext's write paths (the ones DeduplicationJob and extraction use).
/// </summary>
public sealed class OfferSearchIndexTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset EmbeddedAt = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    // ---- AC2: cosine nearest neighbours use the HNSW index ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACosineNearestNeighbourQueryUsesTheHnswIndexAndOrdersByStrictlyIncreasingCosineDistance()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var query = Unit(0);

        // Seeded out of distance order, so the order below comes from the distance, not the ids.
        var far = await AddOfferWithEmbeddingAsync(connectionString, "Far Off", Sum(Unit(0), Scaled(Unit(1), 2f)));
        var mostly = await AddOfferWithEmbeddingAsync(connectionString, "Mostly Other", Sum(Unit(1), Scaled(Unit(0), 0.1f)));
        var slightly = await AddOfferWithEmbeddingAsync(connectionString, "Slightly Off", Sum(Unit(0), Scaled(Unit(1), 0.5f)));
        var exact = await AddOfferWithEmbeddingAsync(connectionString, "Exact Match", Unit(0));

        var rows = await IndexForcedNearestNeighboursAsync(connectionString, query, limit: 4);

        Assert.Equal([exact, slightly, far, mostly], rows.Select(r => r.OfferId));
        Assert.Equal(0d, rows[0].Distance, 6);
        Assert.Equal(1 - (1 / Math.Sqrt(1.25)), rows[1].Distance, 5);
        Assert.Equal(1 - (1 / Math.Sqrt(5)), rows[2].Distance, 5);
        Assert.Equal(1 - (0.1 / Math.Sqrt(1.01)), rows[3].Distance, 5);
        Assert.True(rows[0].Distance < rows[1].Distance, "distances must strictly increase");
        Assert.True(rows[1].Distance < rows[2].Distance, "distances must strictly increase");
        Assert.True(rows[2].Distance < rows[3].Distance, "distances must strictly increase");
    }

    // ---- AC3: to_tsquery matches use the GIN index ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ToTsqueryMatchesTitleCompanyAndSkillsCaseInsensitivelyThroughTheGinIndex()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var matching = await AddOfferWithEmbeddingAsync(connectionString, "Senior .NET Engineer", vector: null, company: "Fictional Corp", requiredSkills: ["LangGraph"]);
        await AddOfferWithEmbeddingAsync(connectionString, "Junior Tester", vector: null, company: "Other Ltd", requiredSkills: ["Manual Testing"]);

        foreach (var term in new[] { "langgraph", "fictional", "engineer" })
        {
            Assert.Equal([matching], await IndexForcedTsQueryIdsAsync(connectionString, term));
        }

        Assert.Empty(await IndexForcedTsQueryIdsAsync(connectionString, "zzabsentterm"));
    }

    // ---- AC4: a new embedding saved through the context is searchable --------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANewEmbeddingSavedThroughTheContextIsSearchableAtDistanceZero()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await AddOfferWithEmbeddingAsync(connectionString, "Fresh Offer", vector: null);
        var vector = Sum(Unit(0), Scaled(Unit(1), 0.25f));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.OfferEmbeddings.Add(new OfferEmbedding(offerId, "fake/embed", new string('c', 64), vector, EmbeddedAt));
            await context.SaveChangesAsync();
        }

        Assert.Equal(["equal"], await RowsAsync(connectionString,
            "SELECT CASE WHEN embedding = vector::vector THEN 'equal' ELSE 'different' END FROM offer_embeddings"));
        var rows = await IndexForcedNearestNeighboursAsync(connectionString, vector, limit: 1);
        Assert.Equal(offerId, rows[0].OfferId);
        Assert.Equal(0d, rows[0].Distance, 6);
    }

    // ---- AC5: a refreshed embedding is searchable, the old one is not at distance 0 ------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARefreshedEmbeddingIsSearchableAtDistanceZeroAndTheOldVectorIsNot()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var oldVector = Unit(0);
        var newVector = Sum(Unit(0), Unit(1));
        var offerId = await AddOfferWithEmbeddingAsync(connectionString, "Refreshed Offer", oldVector);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = await context.OfferEmbeddings.SingleAsync(e => e.OfferId == offerId);
            row.Replace("fake/embed", new string('d', 64), newVector, EmbeddedAt.AddHours(1));
            await context.SaveChangesAsync();
        }

        Assert.Equal(["equal"], await RowsAsync(connectionString,
            "SELECT CASE WHEN embedding = vector::vector THEN 'equal' ELSE 'different' END FROM offer_embeddings"));
        var withNew = await IndexForcedNearestNeighboursAsync(connectionString, newVector, limit: 1);
        Assert.Equal(offerId, withNew[0].OfferId);
        Assert.Equal(0d, withNew[0].Distance, 6);

        var withOld = await IndexForcedNearestNeighboursAsync(connectionString, oldVector, limit: 1);
        Assert.Equal(offerId, withOld[0].OfferId);
        Assert.True(withOld[0].Distance > 0d, "the old vector must not match at distance 0");
        Assert.Equal(1 - (1 / Math.Sqrt(2)), withOld[0].Distance, 5);
    }

    // ---- AC7: wrong-dimension embeddings save with a NULL search embedding ---------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(16)]
    [InlineData(0)]
    public async Task AnEmbeddingOfAnotherDimensionSavesWithANullSearchEmbeddingAndKeepsTheRealArray(int length)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var vector = Enumerable.Range(0, length).Select(i => 0.5f + i).ToArray();
        var offerId = await AddOfferWithEmbeddingAsync(connectionString, "Odd Dimension", vector);

        Assert.Equal(["null"], await RowsAsync(connectionString,
            "SELECT CASE WHEN embedding IS NULL THEN 'null' ELSE 'not-null' END FROM offer_embeddings"));
        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var stored = await fresh.OfferEmbeddings.AsNoTracking().SingleAsync(e => e.OfferId == offerId);
            Assert.Equal(vector, stored.Vector);
        }

        // Refresh to an indexed 1536-element vector first, so the next refresh must clear a non-NULL search
        // embedding: replacing one wrong-dimension array with another would send no vector change to the trigger.
        var indexed = Sum(Unit(0), Scaled(Unit(1), 0.25f));
        await using (var indexing = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = await indexing.OfferEmbeddings.SingleAsync(e => e.OfferId == offerId);
            row.Replace("fake/embed", new string('e', 64), indexed, EmbeddedAt.AddHours(1));
            await indexing.SaveChangesAsync();
        }

        Assert.Equal(["equal"], await RowsAsync(connectionString,
            "SELECT CASE WHEN embedding = vector::vector THEN 'equal' ELSE 'different' END FROM offer_embeddings"));

        var refreshed = Enumerable.Range(0, length).Select(i => -0.25f - i).ToArray();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = await context.OfferEmbeddings.SingleAsync(e => e.OfferId == offerId);
            row.Replace("fake/embed", new string('f', 64), refreshed, EmbeddedAt.AddHours(2));
            await context.SaveChangesAsync();
        }

        Assert.Equal(["null"], await RowsAsync(connectionString,
            "SELECT CASE WHEN embedding IS NULL THEN 'null' ELSE 'not-null' END FROM offer_embeddings"));
        await using (var after = PostgresContainerFixture.NewContext(connectionString))
        {
            var stored = await after.OfferEmbeddings.AsNoTracking().SingleAsync(e => e.OfferId == offerId);
            Assert.Equal(refreshed, stored.Vector);
        }

        // The cleared search embedding no longer answers the indexed query for the vector it was built from.
        Assert.Empty(await IndexForcedNearestNeighboursAsync(connectionString, indexed, limit: 1));
    }

    // ---- AC6: re-extraction updates the search vector; EF never writes it ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReExtractionFlipsTheTsqueryMatchAndEfReadsTheSearchVectorWithoutWritingIt()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await AddOfferWithEmbeddingAsync(connectionString, "Kotlin Engineer", vector: null, company: "Fictional Corp");
        Assert.Equal([offerId], await TsQueryIdsAsync(connectionString, "kotlin"));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var offer = await context.Offers.SingleAsync(o => o.Id == offerId);
            Assert.NotNull(offer.SearchVector);
            offer.ReplaceExtractedFields("Rust Engineer", offer.Url, offer.Company, null, [], [], null, [], [], [], null);
            await context.SaveChangesAsync();
        }

        Assert.Equal([offerId], await TsQueryIdsAsync(connectionString, "rust"));
        Assert.Empty(await TsQueryIdsAsync(connectionString, "kotlin"));
        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var offer = await fresh.Offers.AsNoTracking().SingleAsync(o => o.Id == offerId);
            Assert.NotNull(offer.SearchVector);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private static float[] Unit(int axis)
    {
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[axis] = 1f;
        return vector;
    }

    private static float[] Scaled(float[] vector, float factor) => vector.Select(x => x * factor).ToArray();

    private static float[] Sum(float[] a, float[] b) => a.Zip(b, (x, y) => x + y).ToArray();

    /// <summary>
    /// Runs the nearest-neighbour statement and its EXPLAIN in one transaction with enable_seqscan off, asserts
    /// the plan uses the HNSW index, and returns the rows in order.
    /// </summary>
    private static async Task<List<(long OfferId, double Distance)>> IndexForcedNearestNeighboursAsync(string connectionString, float[] query, int limit)
    {
        const string sql = "SELECT offer_id, embedding <=> @q::vector AS distance FROM offer_embeddings ORDER BY embedding <=> @q::vector LIMIT @limit";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SET LOCAL enable_seqscan = off", connection, transaction))
        {
            await set.ExecuteNonQueryAsync();
        }

        await using (var explain = new NpgsqlCommand("EXPLAIN " + sql, connection, transaction))
        {
            explain.Parameters.AddWithValue("q", query);
            explain.Parameters.AddWithValue("limit", limit);
            var plan = await ReadPlanAsync(explain);
            Assert.Contains(plan, line => line.Contains("IX_offer_embeddings_embedding", StringComparison.Ordinal));
        }

        var rows = new List<(long OfferId, double Distance)>();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("q", query);
            command.Parameters.AddWithValue("limit", limit);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetInt64(0), reader.GetDouble(1)));
            }
        }

        await transaction.CommitAsync();
        return rows;
    }

    /// <summary>Runs the to_tsquery statement and its EXPLAIN in one transaction with enable_seqscan off.</summary>
    private static async Task<List<long>> IndexForcedTsQueryIdsAsync(string connectionString, string term)
    {
        const string sql = "SELECT id FROM offers WHERE search_vector @@ to_tsquery('simple', @term)";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SET LOCAL enable_seqscan = off", connection, transaction))
        {
            await set.ExecuteNonQueryAsync();
        }

        await using (var explain = new NpgsqlCommand("EXPLAIN " + sql, connection, transaction))
        {
            explain.Parameters.AddWithValue("term", term);
            var plan = await ReadPlanAsync(explain);
            Assert.Contains(plan, line =>
                line.Contains("Bitmap Index Scan", StringComparison.Ordinal)
                && line.Contains("IX_offers_search_vector", StringComparison.Ordinal));
        }

        var ids = new List<long>();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("term", term);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        await transaction.CommitAsync();
        return ids;
    }

    private static async Task<List<string>> ReadPlanAsync(NpgsqlCommand explain)
    {
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            plan.Add(reader.GetString(0));
        }

        return plan;
    }

    private static async Task<List<long>> TsQueryIdsAsync(string connectionString, string term)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands = { new NpgsqlBatchCommand("SELECT id FROM offers WHERE search_vector @@ to_tsquery('simple', @term) ORDER BY id") },
        };
        batch.BatchCommands[0].Parameters.AddWithValue("term", term);
        await using var reader = await batch.ExecuteReaderAsync();
        var values = new List<long>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetInt64(0));
        }

        return values;
    }

    private static async Task<List<string>> RowsAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        var rows = new List<string>();
        await using var reader = await batch.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Creates a raw offer, its normalized offer and (optionally) an embedding row, through EF.</summary>
    private static async Task<long> AddOfferWithEmbeddingAsync(
        string connectionString, string title, float[]? vector, string? company = null, string[]? requiredSkills = null)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", FetchedAt, "Made-up payload", new string('a', 64));
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var offer = new Offer(title, $"https://example.test/{Guid.NewGuid():N}", raw.Id)
        {
            Company = company,
            RequiredSkills = requiredSkills ?? [],
        };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        if (vector is not null)
        {
            context.OfferEmbeddings.Add(new OfferEmbedding(offer.Id, "fake/embed", new string('b', 64), vector, EmbeddedAt));
            await context.SaveChangesAsync();
        }

        return offer.Id;
    }
}
