using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

/// <summary>Every migration goes up, down and up again without touching what it doesn't own. One file per area; this one holds what they share.</summary>
public sealed partial class MigrationReversibilityTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly string[] LatestTables = ["app_settings", "application_helper_submits", "cost_approvals", "cv_tailoring_attempts", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_criteria_checks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers", "source_filters"];
    private static readonly string[] HelperSubmitsTables = ["app_settings", "application_helper_submits", "cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_criteria_checks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers", "source_filters"];
    private static readonly string[] SourceFiltersTables = ["app_settings", "cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_criteria_checks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers", "source_filters"];
    private static readonly string[] AppSettingsTables = ["app_settings", "cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_criteria_checks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] SourceCriteriaTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_criteria_checks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] MaterialChunksTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] OfferSourcesTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] CvVersionsTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] OwnerMaterialTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] PgvectorTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] SchedulerTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_profile", "pipeline_scheduler", "raw_offers"];
    private static readonly string[] ProfileEmbeddingColumns = ["profile_version bpchar NO", "model text NO", "text_hash bpchar NO", "embedding vector NO", "embedded_at timestamptz NO"];
    private static readonly string[] OwnerCvTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_profile", "raw_offers"];
    private static readonly string[] OwnerProfileTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_profile", "raw_offers"];
    private static readonly string[] CostApprovalTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] FeedbackTables = ["digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] DigestTables = ["digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] ScoreTables = ["offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] EmbeddingTables = ["offer_embeddings", "offer_extractions", "offer_salary_ranges", "offers", "raw_offers"];
    private static readonly string[] ExtractionTables = ["offer_extractions", "offer_salary_ranges", "offers", "raw_offers"];
    private static readonly string[] InitialTables = ["offer_salary_ranges", "offers", "raw_offers"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InitialMigrationOnEmptyTablesRevertsToNothingAndAppliesAgain()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(0, await context.RawOffers.CountAsync());
            Assert.Equal(0, await context.Offers.CountAsync());
            Assert.Equal(0, await context.SalaryRanges.CountAsync());
            Assert.Equal(0, await context.OfferExtractions.CountAsync());
            Assert.Equal(0, await context.OfferEmbeddings.CountAsync());
            Assert.Equal(0, await context.OfferScores.CountAsync());
            Assert.Equal(0, await context.Digests.CountAsync());
            Assert.Equal(0, await context.DigestItems.CountAsync());
            Assert.Equal(0, await context.DigestFeedback.CountAsync());
            Assert.Equal(0, await context.OwnerProfiles.CountAsync());

            await context.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
        }

        Assert.Empty(await OfferTablesPresentAsync(connectionString));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Empty(await context.Database.GetAppliedMigrationsAsync());
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.Database.MigrateAsync();
        }

        Assert.Equal(LatestTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(1L, await VectorExtensionCountAsync(connectionString));
        var schema = await SchemaColumnsAsync(connectionString);
        Assert.Contains(schema, line => line.StartsWith("offer_embeddings.vector _float4 NO", StringComparison.Ordinal));
        Assert.Contains(schema, line => line.StartsWith("offer_embeddings.embedding vector YES", StringComparison.Ordinal));
        Assert.Equal(
            ProfileEmbeddingColumns,
            schema.Where(line => line.StartsWith("profile_embeddings.", StringComparison.Ordinal))
                .Select(line => line["profile_embeddings.".Length..].TrimEnd()).ToList());
        // udt_name alone cannot tell dimensionless vector from vector(1536): check the declared types.
        Assert.Equal(["vector"], await RowsAsync(connectionString,
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'profile_embeddings'::regclass AND attname = 'embedding'"));
        Assert.Equal([$"vector({OfferEmbedding.SearchDimensions})"], await RowsAsync(connectionString,
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'offer_embeddings'::regclass AND attname = 'embedding'"));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(CompiledMigrationCount, (await context.Database.GetAppliedMigrationsAsync()).Count());
            Assert.Equal(0, await context.OwnerProfiles.CountAsync());
            Assert.Equal(0, await context.OwnerCvs.CountAsync());
        }
    }

    private static async Task SeedFeedbackAsync(string connectionString, long digestItemId, string vote)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (@item, @vote, now());",
            connection);
        command.Parameters.AddWithValue("item", digestItemId);
        command.Parameters.AddWithValue("vote", vote);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedProfileEmbeddingAsync(string connectionString)
    {
        // Dimensionless storage: a short vector is as valid as the pinned model's 1536 elements.
        float[] vector = [0.5f, 0.25f];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO profile_embeddings (profile_version, model, text_hash, embedding, embedded_at) "
            + "VALUES (repeat('e', 64), 'fake/embed-a', repeat('b', 64), @vector::vector, now());",
            connection);
        command.Parameters.AddWithValue("vector", vector);
        await command.ExecuteNonQueryAsync();
    }

    // ---- #126 AC10: the model matches the migrations --------------------------------------------------------

    [Fact]
    public void TheModelHasNoPendingChangesAgainstTheMigrations()
    {
        using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
        Assert.False(context.Database.HasPendingModelChanges());
    }

    private static async Task<long> VectorExtensionCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_extension WHERE extname = 'vector'", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>Every table the revert must keep, with a 1536-element and a 16-element embedding.</summary>
    private static async Task SeedEveryTableWithSearchEmbeddingsAsync(string connectionString)
    {
        await SeedAllFourTablesAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO raw_offers (id, source, external_id, fetched_at, payload, content_hash) "
            + "VALUES (2, 'fixture', 'x-2', now(), 'Made-up offer https://example.test/2', repeat('a', 64));");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offers (id, raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills) "
            + "VALUES (2, 2, 'Designer', 'https://example.test/2', '{B2B}', '{}', '{Figma}', '{}');");
        await SeedEmbeddingOfLengthAsync(connectionString, offerId: 1, OfferEmbedding.SearchDimensions);
        await SeedEmbeddingOfLengthAsync(connectionString, offerId: 2, 16);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES (1, '\\x255044462d', 'fictional.pdf', 'Fictional text.', 'Pdf', 5, repeat('f', 64), now());");
    }

    private static async Task SeedEmbeddingOfLengthAsync(string connectionString, long offerId, int length)
    {
        var vector = Enumerable.Range(0, length).Select(i => i == 0 ? 0.5f : 0.25f).ToArray();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO offer_embeddings (offer_id, model, text_hash, vector, embedded_at) VALUES (@id, 'fake/embed-a', repeat('b', 64), @vector, now());",
            connection);
        command.Parameters.AddWithValue("id", offerId);
        command.Parameters.AddWithValue("vector", vector);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every column of every row of the eleven tables AddOwnerCv must keep, digest_items and owner_profile included.</summary>
    private static async Task<List<string>> EveryTableButCvRowsAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || to_jsonb(m)::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            ORDER BY 1
            """);
        Assert.Equal(11, rows.Count);
        return rows;
    }

    /// <summary>The number of migrations this build contains, so the history counts follow new migrations.</summary>
    private static int CompiledMigrationCount
    {
        get
        {
            using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
            return context.Database.GetMigrations().Count();
        }
    }

    private static async Task MigrateToAsync(string connectionString, string target)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    /// <summary>Every column of the public schema, by table, so Down can be shown to restore it exactly.</summary>
    private static Task<List<string>> SchemaColumnsAsync(string connectionString) => RowsAsync(
        connectionString,
        """
        SELECT table_name || '.' || column_name || ' ' || udt_name || ' ' || is_nullable || ' ' || coalesce(column_default, '')
        FROM information_schema.columns WHERE table_schema = 'public' ORDER BY table_name, ordinal_position
        """);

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

    private static Task SeedCostApprovalAsync(string connectionString) => ExecuteAsync(
        connectionString,
        "INSERT INTO cost_approvals (environment, assumptions_hash, projected_monthly_usd, warning, breakdown, created_at, expires_at) "
        + "VALUES ('staging', repeat('a', 64), 12.5, false, '[]', now(), now() + interval '30 days');");

    /// <summary>Every table in the public schema except EF's migration history, so an unexpected extra table shows.</summary>
    private static async Task<List<string>> AllAppTablesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory' ORDER BY table_name",
            connection);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>Every column of every row of the eight tables AddDigestFeedback must keep, the digest tables included.</summary>
    private static async Task<List<string>> EightTableRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || to_jsonb(m)::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(8, rows.Count);
        return rows;
    }

    private static async Task SeedDigestAsync(string connectionString, long digestId, int position)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digests (id, composed_at, profile_version, offer_count) VALUES (@id, now(), repeat('c', 64), 1);",
            connection);
        command.Parameters.AddWithValue("id", digestId);
        await command.ExecuteNonQueryAsync();
        await SeedDigestItemAsync(connectionString, digestId, position);
    }

    private static async Task SeedDigestItemAsync(string connectionString, long digestId, int position)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_items (digest_id, offer_id, position, score) VALUES (@digest, 1, @position, 70);",
            connection);
        command.Parameters.AddWithValue("digest", digestId);
        command.Parameters.AddWithValue("position", position);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await batch.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(string connectionString, string table)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = table switch
        {
            "offers" => new NpgsqlCommand("SELECT count(*) FROM offers", connection),
            "digests" => new NpgsqlCommand("SELECT count(*) FROM digests", connection),
            "digest_items" => new NpgsqlCommand("SELECT count(*) FROM digest_items", connection),
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> HistoryCountAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return (await context.Database.GetAppliedMigrationsAsync()).Count();
    }

    private static async Task SeedScoreAsync(string connectionString, char profileVersionDigit)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO offer_scores (offer_id, profile_version, content_hash, status, score, reason, gaps, attempts, cost_usd, scored_at)
                VALUES (1, repeat(@digit, 64), repeat('a', 64), 'Succeeded', 70, 'Fits.', '{Python}', 1, 0.001, now());
            """,
            connection);
        command.Parameters.AddWithValue("digit", profileVersionDigit.ToString());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteOfferAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM offer_embeddings; DELETE FROM offers WHERE id = 1;", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedEmbeddingAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO offer_embeddings (offer_id, model, text_hash, vector, embedded_at) VALUES (1, 'fake/embed-a', repeat('b', 64), '{0.5,0.25}', now());",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedAllFourTablesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO raw_offers (id, source, external_id, fetched_at, payload, content_hash)
                VALUES (1, 'fixture', 'x-1', now(), 'Made-up offer https://example.test/1', repeat('a', 64));
            INSERT INTO offers (id, raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills)
                VALUES (1, 1, 'Engineer', 'https://example.test/1', '{B2B}', '{}', '{C#}', '{}');
            INSERT INTO offer_salary_ranges (id, offer_id, position, contract_type, min, max, currency, period)
                VALUES (1, 1, 0, 'B2B', 180, 220, 'PLN', 'Hour');
            INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, cost_usd, extracted_at)
                VALUES (1, repeat('a', 64), 'Succeeded', 1, 0.001, now());
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> OfferTablesPresentAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name = ANY(@names) ORDER BY table_name",
            connection);
        command.Parameters.AddWithValue("names", LatestTables);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
