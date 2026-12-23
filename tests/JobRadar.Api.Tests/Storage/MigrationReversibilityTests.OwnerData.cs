using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

/// <summary>The owner's profile, CV, CV versions and material.</summary>
public sealed partial class MigrationReversibilityTests
{
    // ---- M1-T5 AC1: AddOwnerProfile adds and drops only owner_profile -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOwnerProfileDropsOnlyTheProfileAndReapplyingRecreatesItEmpty()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCostApprovals");
        Assert.Equal(CostApprovalTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        var before = await TenTableRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOwnerProfile");
        }

        Assert.Equal(OwnerProfileTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(8, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await TenTableRowsAsync(connectionString));
        Assert.Equal(
            ["id integer", "preferences character varying(8000)", "hard_filters jsonb", "version character(64)", "updated_at timestamp with time zone"],
            await OwnerProfileColumnsAsync(connectionString));
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        Assert.Equal(["[]"], await OwnerProfileHardFiltersAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddCostApprovals");
        }

        Assert.Equal(CostApprovalTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await TenTableRowsAsync(connectionString));

        // Scoped to its own target schema: reapplying only AddOwnerProfile, as the later snapshot columns would change digest_items.
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOwnerProfile");
        }

        Assert.Equal(OwnerProfileTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(8, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await TenTableRowsAsync(connectionString));
        Assert.Empty(await OwnerProfileHardFiltersAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondOwnerProfileRowIsRejectedByTheSingleRowCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (2, 'Another fictional row.', repeat('f', 64), now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(["[]"], await OwnerProfileHardFiltersAsync(connectionString));
    }

    // ---- #69 AC12: AddOwnerCv adds and drops only owner_cv ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOwnerCvDropsOnlyTheCvAndReapplyingKeepsEveryOlderTablesRows()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOwnerCv");
        Assert.Equal(OwnerCvTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(10, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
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
        Assert.Equal(1L, await OwnerCvCountAsync(connectionString));
        var before = await EveryTableButCvRowsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddDigestItemSnapshots");

        Assert.Equal(OwnerProfileTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(9, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EveryTableButCvRowsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOwnerCv");

        Assert.Equal(OwnerCvTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(10, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EveryTableButCvRowsAsync(connectionString));
        Assert.Equal(0L, await OwnerCvCountAsync(connectionString));
    }

    // ---- #136 AC1, AC2: AddOwnerMaterial adds and drops only owner_material ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOwnerMaterialDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Scoped to its own target schema: the predecessor (AddPipelineSchedulerLastRun) is seeded and snapshotted
        // before Up, so a change Up itself made to an existing table would show. The full scheduler and profile
        // embedding rows are compared too. AddPipelineSchedulerLastRun adds only a column, so the table set is
        // still PgvectorTables.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPipelineSchedulerLastRun");
        Assert.Equal(PgvectorTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(14, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true;");
        var rowsBefore = await EveryTableRowSnapshotAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddOwnerMaterial");

        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        var addedColumns = (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).ToList();
        Assert.Equal(5, addedColumns.Count);
        Assert.All(addedColumns, column => Assert.StartsWith("owner_material.", column, StringComparison.Ordinal));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("owner_material.", StringComparison.Ordinal)).ToList());
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Note', 'Fictional note.', 'Fictional note body.', now());");
        Assert.Equal(2L, await OwnerMaterialCountAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPipelineSchedulerLastRun");

        Assert.Equal(PgvectorTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(14, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOwnerMaterial");

        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await OwnerMaterialCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("owner_material.", StringComparison.Ordinal)).ToList());
    }

    // ---- #137 AC3: AddMaterialChunks adds and drops only material_chunks ------------------------------------

    private static readonly string[] MaterialChunkColumns =
    [
        "id int8 NO", "source_kind varchar NO", "source_id int8 NO", "ordinal int4 NO", "text text NO",
        "text_hash bpchar NO", "model text NO", "embedding _float4 NO", "embedded_at timestamptz NO",
    ];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddMaterialChunksDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Seed the predecessor (AddOfferSources) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOfferSources");
        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now();");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now()), "
            + "('Note', 'Fictional note.', 'Fictional note body.', now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at) "
            + "VALUES ('Board', 'src-333333333333', 'Rss', 'https://example.test/feed', NULL, true, now(), now());");
        var rowsBefore = await EveryTableRowSnapshotWithSourcesAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddMaterialChunks");

        Assert.Equal(MaterialChunksTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(18, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithSourcesAsync(connectionString));
        var addedColumns = (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).ToList();
        Assert.All(addedColumns, column => Assert.StartsWith("material_chunks.", column, StringComparison.Ordinal));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("material_chunks.", StringComparison.Ordinal)).ToList());
        Assert.Equal(MaterialChunkColumns, await RowsAsync(connectionString,
            "SELECT column_name || ' ' || udt_name || ' ' || is_nullable FROM information_schema.columns "
            + "WHERE table_schema = 'public' AND table_name = 'material_chunks' ORDER BY ordinal_position"));
        await ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Fictional CV chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5,0.25}}', now()), "
            + $"('Material', 1, 0, 'Fictional material chunk.', '{new string('b', 64)}', 'test/embedding-model', '{{0.125}}', now());");
        Assert.Equal(2L, await MaterialChunkCountAsync(connectionString));
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Another fictional chunk.', '{new string('c', 64)}', 'test/embedding-model', '{{1}}', now());"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        await MigrateToAsync(connectionString, "AddOfferSources");

        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithSourcesAsync(connectionString));

        await MigrateToAsync(connectionString, "AddMaterialChunks");

        Assert.Equal(MaterialChunksTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(18, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await MaterialChunkCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithSourcesAsync(connectionString));
    }

    // ---- #298 AC3, AC4: AddCvTailoringAttempts backfills committed attempts and drops only its table ----------

    private static readonly string[] CvTailoringAttemptColumns = ["offer_id int8 NO", "upload_id uuid NO", "attempt int4 NO", "reserved_at timestamptz NO"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddCvTailoringAttemptsBackfillsOneRowPerCommittedAttemptAtTheMigrationTimeAndRevertsWithNoDataLost()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddApplicationHelperSubmits");
        Assert.Equal(HelperSubmitsTables, await AllAppTablesAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at) VALUES (now());");
        // The seed already queued one version with attempts 0; add one counted once and one queued 40 days ago with all 3.
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, result_text, evidence, attempts, queued_at) VALUES "
            + "(1, '00000000-0000-0000-0000-000000000001', 'Ready', 'Fictional result.', '[\"Fictional\"]', 1, now() - interval '2 days'), "
            + "(1, '00000000-0000-0000-0000-000000000003', 'Failed', NULL, NULL, 3, now() - interval '40 days');");
        var rowsBefore = await EveryRowButTailoringAttemptsAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await MigrateToAsync(connectionString, "AddCvTailoringAttempts");
        var after = DateTimeOffset.UtcNow.AddSeconds(1);

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(CvTailoringAttemptColumns, await RowsAsync(connectionString,
            "SELECT column_name || ' ' || udt_name || ' ' || is_nullable FROM information_schema.columns "
            + "WHERE table_schema = 'public' AND table_name = 'cv_tailoring_attempts' ORDER BY ordinal_position"));
        await AssertBackfilledAsync(connectionString, before, after);
        Assert.Equal(rowsBefore, await EveryRowButTailoringAttemptsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddApplicationHelperSubmits");

        Assert.Equal(HelperSubmitsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(25, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowButTailoringAttemptsAsync(connectionString));

        before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await MigrateToAsync(connectionString, "AddCvTailoringAttempts");
        after = DateTimeOffset.UtcNow.AddSeconds(1);

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(CompiledMigrationCount, await HistoryCountAsync(connectionString));
        await AssertBackfilledAsync(connectionString, before, after);
        Assert.Equal(rowsBefore, await EveryRowButTailoringAttemptsAsync(connectionString));
    }

    /// <summary>One row per committed attempt (1 of the first counted version, 1..3 of the other), all at one migration time.</summary>
    private static async Task AssertBackfilledAsync(string connectionString, DateTimeOffset before, DateTimeOffset after)
    {
        Assert.Equal(
            ["00000000-0000-0000-0000-000000000001 1", "00000000-0000-0000-0000-000000000003 1", "00000000-0000-0000-0000-000000000003 2", "00000000-0000-0000-0000-000000000003 3"],
            await RowsAsync(connectionString, "SELECT upload_id::text || ' ' || attempt FROM cv_tailoring_attempts ORDER BY upload_id, attempt"));
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT min(reserved_at), max(reserved_at), count(*) FILTER (WHERE reserved_at >= @since) FROM cv_tailoring_attempts", connection);
        command.Parameters.AddWithValue("since", DateTimeOffset.UtcNow.AddDays(-31));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var first = new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero);
        Assert.Equal(first, new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero));
        Assert.InRange(first, before, after);
        Assert.Equal(4L, reader.GetInt64(2));
    }

    /// <summary>Every column of every row of every table but cv_tailoring_attempts, read from the catalog.</summary>
    private static async Task<List<string>> EveryRowButTailoringAttemptsAsync(string connectionString)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name NOT IN ('__EFMigrationsHistory', 'cv_tailoring_attempts') ORDER BY table_name");
        Assert.Equal(HelperSubmitsTables, tables);
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{t} ' || to_jsonb(x)::text FROM {t} x")) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    // ---- #229 AC9, AC10: AddAppSettings adds and drops only app_settings ---------------------------------------

    private static readonly string[] AppSettingsColumns = ["id int4 NO", "language varchar NO", "updated_at timestamptz NO"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddAppSettingsDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Seed the predecessor (AddCvVersionRetrySchedule) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCvVersionRetrySchedule");
        Assert.Equal(SourceCriteriaTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(20, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now();");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now()), "
            + "('Note', 'Fictional note.', 'Fictional note body.', now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, criteria, run_requested_at) "
            + "VALUES ('Feed', 'src-333333333333', 'Rss', 'https://example.test/feed', NULL, true, now(), now(), NULL, NULL), "
            + """('Board', 'src-444444444444', 'JustJoinIt', 'https://example.test/api', 'remote ok', false, now(), now(), '{"criteria": [{"id": "c1"}]}', now());""");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Fictional CV chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5,0.25}}', now()), "
            + $"('Material', 1, 0, 'Fictional material chunk.', '{new string('b', 64)}', 'test/embedding-model', '{{0.125}}', now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_criteria_checks (raw_offer_id, content_hash, outcome, verdicts, reason_code, cost_usd, checked_at) "
            + """VALUES (1, repeat('a', 64), 'Dropped', '[{"criterion": "c1", "verdict": "fails", "probability": 0.9}]', 'fails', 0.00004, now());""");
        var rowsBefore = await EveryRowBeforeAppSettingsAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddAppSettings");

        Assert.Equal(AppSettingsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(21, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeAppSettingsAsync(connectionString));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("app_settings.", StringComparison.Ordinal)).ToList());
        Assert.Equal(AppSettingsColumns, await RowsAsync(connectionString,
            "SELECT column_name || ' ' || udt_name || ' ' || is_nullable FROM information_schema.columns "
            + "WHERE table_schema = 'public' AND table_name = 'app_settings' ORDER BY ordinal_position"));
        Assert.Equal(0L, await AppSettingsCountAsync(connectionString));
        await ExecuteAsync(connectionString, "INSERT INTO app_settings (id, language, updated_at) VALUES (1, 'en', now());");
        var secondRow = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString, "INSERT INTO app_settings (id, language, updated_at) VALUES (2, 'pl', now());"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, secondRow.SqlState);
        var otherLanguage = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString, "UPDATE app_settings SET language = 'de' WHERE id = 1;"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, otherLanguage.SqlState);
        Assert.Equal(1L, await AppSettingsCountAsync(connectionString));

        await MigrateToAsync(connectionString, "AddCvVersionRetrySchedule");

        Assert.Equal(SourceCriteriaTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(20, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeAppSettingsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddAppSettings");

        Assert.Equal(AppSettingsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(21, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await AppSettingsCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeAppSettingsAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAppSettingsRowWithAnotherLanguageIsRejectedByTheCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString, "INSERT INTO app_settings (id, language, updated_at) VALUES (1, 'de', now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(0L, await AppSettingsCountAsync(connectionString));
    }

    /// <summary>Every column of every row of the nineteen tables AddAppSettings must keep.</summary>
    private static async Task<List<string>> EveryRowBeforeAppSettingsAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'source ' || to_jsonb(os)::text FROM offer_sources os
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'check ' || to_jsonb(cc)::text FROM offer_criteria_checks cc
            ORDER BY 1
            """);
        rows.AddRange(await EveryRowWithoutSourceCriteriaAsync(connectionString));
        return rows;
    }

    private static async Task<long> AppSettingsCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM app_settings", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMaterialChunkRowWithAnotherSourceKindIsRejectedByTheCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Other', 1, 0, 'Fictional chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5}}', now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(0L, await MaterialChunkCountAsync(connectionString));
    }

    /// <summary>Every column of every row of the seventeen tables AddMaterialChunks must keep.</summary>
    private static async Task<List<string>> EveryTableRowSnapshotWithSourcesAsync(string connectionString)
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
            UNION ALL SELECT 'cv ' || to_jsonb(v)::text FROM owner_cv v
            UNION ALL SELECT 'cv_version ' || to_jsonb(cv)::text FROM cv_versions cv
            UNION ALL SELECT 'material ' || to_jsonb(mat)::text FROM owner_material mat
            UNION ALL SELECT 'source ' || to_jsonb(os)::text FROM offer_sources os
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(21, rows.Count);
        return rows;
    }

    // ---- #181 AC9: AddCvVersionRetrySchedule adds and drops only cv_versions.next_attempt_at ------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddCvVersionRetryScheduleDropsOnlyNextAttemptAtAndKeepsQueuedAndReadyRows()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddSourceCriteria");
        Assert.Equal(19, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, result_text, evidence, attempts, queued_at) "
            + "VALUES (1, gen_random_uuid(), 'Ready', 'Fictional line.', '[\"Fictional line.\"]'::jsonb, 1, now());");
        var versionsBefore = await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v ORDER BY status");
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddCvVersionRetrySchedule");

        Assert.Equal(20, await HistoryCountAsync(connectionString));
        Assert.Equal(["cv_versions.next_attempt_at timestamptz YES"],
            (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).Select(c => string.Join(' ', c.Split(' ').Take(3))).ToList());
        Assert.Equal(["null", "null"], await RowsAsync(connectionString, "SELECT coalesce(next_attempt_at::text, 'null') FROM cv_versions"));
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, attempts, queued_at) VALUES (1, gen_random_uuid(), 'Generating', 'Legacy.', 0, now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, result_text, evidence, attempts, queued_at) "
            + "VALUES (1, gen_random_uuid(), 'Ready', 'Seeded.', '[\"Seeded.\"]'::jsonb, 1, now());");
        await ExecuteAsync(connectionString, "DELETE FROM cv_versions WHERE source_text = 'Legacy.' OR result_text = 'Seeded.';");

        await MigrateToAsync(connectionString, "AddSourceCriteria");

        Assert.Equal(19, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(versionsBefore, await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v ORDER BY status"));
    }

    private static async Task<long> MaterialChunkCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM material_chunks", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOwnerMaterialRowWithAnotherKindIsRejectedByTheCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Other', 'Fictional title.', 'Fictional body.', now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(0L, await OwnerMaterialCountAsync(connectionString));
    }

    // ---- #176 AC9: AddCvVersions adds owner_cv.upload_id and cv_versions, and drops only those -----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddCvVersionsDropsOnlyCvVersionsAndTheUploadIdAndKeepsTheCvAndMaterial()
    {
        // Scoped to its own target schema: the predecessor (AddOwnerMaterial) is seeded and snapshotted before Up, so a
        // change Up made to an existing row or column would show.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOwnerMaterial");
        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now()), "
            + "('Note', 'Fictional note.', 'Fictional note body.', now());");
        var rowsBefore = await EveryTableRowSnapshotAsync(connectionString);
        var materialBefore = await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id");
        Assert.Equal(2, materialBefore.Count);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddCvVersions");

        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(materialBefore, await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id"));
        var firstUploadId = Assert.Single(await RowsAsync(connectionString, "SELECT upload_id::text FROM owner_cv WHERE upload_id IS NOT NULL"));
        Assert.Contains("owner_cv.upload_id uuid NO gen_random_uuid()", await SchemaColumnsAsync(connectionString));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString))
            .Where(c => !c.StartsWith("cv_versions.", StringComparison.Ordinal) && !c.StartsWith("owner_cv.upload_id ", StringComparison.Ordinal)).ToList());
        Assert.Equal(
            ["CREATE UNIQUE INDEX \"PK_cv_versions\" ON public.cv_versions USING btree (offer_id, upload_id)"],
            await RowsAsync(connectionString, "SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'cv_versions' ORDER BY indexname"));
        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v"));
        await ExecuteAsync(connectionString, $"INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) VALUES (1, '{firstUploadId}', 'Generating', 'Fictional text.', now());");
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            $"INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) VALUES (1, '{firstUploadId}', 'Generating', 'Fictional text.', now());"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        await MigrateToAsync(connectionString, "AddOwnerMaterial");

        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(materialBefore, await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id"));

        await MigrateToAsync(connectionString, "AddCvVersions");

        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v"));
        var secondUploadId = Assert.Single(await RowsAsync(connectionString, "SELECT upload_id::text FROM owner_cv WHERE upload_id IS NOT NULL"));
        Assert.NotEqual(firstUploadId, secondUploadId);
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(materialBefore, await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletingAnOfferDeletesItsCvVersions()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await ExecuteAsync(connectionString, "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) VALUES (1, gen_random_uuid(), 'Generating', 'Fictional text.', now());");

        await DeleteOfferAsync(connectionString);

        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v"));
    }

    /// <summary>
    /// Every column of every row of the fourteen tables AddOwnerMaterial must keep, the full scheduler and profile
    /// embedding rows included; the CV without upload_id (added later by AddCvVersions), so it compares across both schemas.
    /// </summary>
    private static async Task<List<string>> EveryTableRowSnapshotAsync(string connectionString)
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
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(17, rows.Count);
        return rows;
    }

    private static async Task<long> OwnerMaterialCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM owner_material", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondOwnerCvRowIsRejectedByTheSingleRowCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        const string Insert = "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES ({0}, '\\x255044462d', 'fictional.pdf', 'Fictional text.', 'Pdf', 5, repeat('f', 64), now());";
        await ExecuteAsync(connectionString, string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, 1));

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(connectionString, string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, 2)));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(1L, await OwnerCvCountAsync(connectionString));
    }

    private static async Task<long> OwnerCvCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM owner_cv", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>Every column of every row of the ten tables AddOwnerProfile must keep.</summary>
    private static async Task<List<string>> TenTableRowsAsync(string connectionString)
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
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(10, rows.Count);
        return rows;
    }

    private static async Task<List<string>> OwnerProfileColumnsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT column_name || ' ' || data_type || coalesce('(' || character_maximum_length || ')', '') FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'owner_profile' ORDER BY ordinal_position",
            connection);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private static async Task<List<string>> OwnerProfileHardFiltersAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT hard_filters::text FROM owner_profile ORDER BY id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
