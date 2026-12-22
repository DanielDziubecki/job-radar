using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

/// <summary>The scheduler, the offer sources and the cost approvals.</summary>
public sealed partial class MigrationReversibilityTests
{
    // ---- M1-T11 AC13: AddCostApprovals reverts and re-applies without touching the older tables -----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddCostApprovalsDropsOnlyTheApprovalsAndReapplyingKeepsEveryOlderTablesRows()
    {
        // Scoped to its own target schema: the database is at AddCostApprovals, not at the latest migration.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCostApprovals");
        Assert.Equal(CostApprovalTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO cost_approvals (environment, assumptions_hash, projected_monthly_usd, warning, breakdown, created_at, expires_at) "
            + "VALUES ('staging', repeat('a', 64), 12.5, false, '[]', now(), now() + interval '30 days');");
        var before = await EightTableRowsAsync(connectionString);
        var feedbackBefore = await FeedbackRowSnapshotAsync(connectionString);
        Assert.Single(feedbackBefore);
        Assert.Equal(1, await CostApprovalCountAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigestFeedback");
        }

        Assert.Equal(FeedbackTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(6, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));
        Assert.Equal(feedbackBefore, await FeedbackRowSnapshotAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddCostApprovals");
        }

        Assert.Equal(CostApprovalTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));
        Assert.Equal(feedbackBefore, await FeedbackRowSnapshotAsync(connectionString));
        Assert.Equal(0, await CostApprovalCountAsync(connectionString));
    }

    // ---- #66 AC12: AddPipelineScheduler adds and drops only pipeline_scheduler -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddPipelineSchedulerDropsOnlyItsTableAndReapplyingCreatesItWithTheSeedRow()
    {
        // Scoped to its own target schema: setup and reapply both target AddPipelineScheduler explicitly, so the
        // later search columns never enter the row comparison.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPipelineScheduler");
        Assert.Equal(SchedulerTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(11, await HistoryCountAsync(connectionString));
        Assert.Equal(["1 False"], await SchedulerRowsAsync(connectionString));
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
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true;");
        var rowsBefore = await EveryTableButCvRowsAsync(connectionString);
        var cvBefore = await RowsAsync(connectionString, "SELECT to_jsonb(c)::text FROM owner_cv c");
        var schemaBefore = (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("pipeline_scheduler.", StringComparison.Ordinal)).ToList();

        await MigrateToAsync(connectionString, "AddOwnerCv");

        Assert.Equal(OwnerCvTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(10, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableButCvRowsAsync(connectionString));
        Assert.Equal(cvBefore, await RowsAsync(connectionString, "SELECT to_jsonb(c)::text FROM owner_cv c"));

        await MigrateToAsync(connectionString, "AddPipelineScheduler");

        Assert.Equal(SchedulerTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(11, await HistoryCountAsync(connectionString));
        Assert.Equal(["1 False"], await SchedulerRowsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableButCvRowsAsync(connectionString));
    }

    // ---- #163 AC8: AddOfferSources adds and drops only offer_sources ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOfferSourcesDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Seed the predecessor before Up so the snapshot also exposes any changes made by Up itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCvVersions");
        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now();");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Note', 'Fictional note.', 'Fictional note body.', now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        var rowsBefore = await EveryTableRowSnapshotWithMaterialAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddOfferSources");

        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithMaterialAsync(connectionString));
        var addedColumns = (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).ToList();
        Assert.Equal(13, addedColumns.Count);
        Assert.All(addedColumns, column => Assert.StartsWith("offer_sources.", column, StringComparison.Ordinal));
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, last_run_at, last_status, offers_read, failure_reason) "
            + "VALUES ('Board', 'src-111111111111', 'Rss', 'https://example.test/feed', NULL, true, now(), now(), now(), 'Succeeded', 3, NULL);");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at) "
            + "VALUES ('Other board', 'src-222222222222', 'JustJoinIt', 'https://example.test/api', 'remote ok', false, now(), now());");
        Assert.Equal(2L, await OfferSourceCountAsync(connectionString));

        await MigrateToAsync(connectionString, "AddCvVersions");

        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithMaterialAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOfferSources");

        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await OfferSourceCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithMaterialAsync(connectionString));
    }

    /// <summary>Every column of every row of the sixteen tables AddOfferSources must keep.</summary>
    private static async Task<List<string>> EveryTableRowSnapshotWithMaterialAsync(string connectionString)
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
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(20, rows.Count);
        return rows;
    }

    private static async Task<long> OfferSourceCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM offer_sources", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    // ---- #239 AC1/AC2: AddSourceCriteria adds and drops only its three columns and offer_criteria_checks -------

    private static readonly string[] SourceCriteriaColumns =
    [
        "digest_items.criteria_marks jsonb YES ",
        "offer_criteria_checks.raw_offer_id int8 NO ",
        "offer_criteria_checks.content_hash bpchar NO ",
        "offer_criteria_checks.outcome varchar NO ",
        "offer_criteria_checks.verdicts jsonb YES ",
        "offer_criteria_checks.reason_code varchar YES ",
        "offer_criteria_checks.cost_usd numeric YES ",
        "offer_criteria_checks.checked_at timestamptz NO ",
        "offer_sources.criteria jsonb YES ",
        "offer_sources.run_requested_at timestamptz YES ",
    ];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddSourceCriteriaDropsOnlyItsColumnsAndTableAndKeepsEveryRow()
    {
        // Seed the predecessor (AddMaterialChunks) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddMaterialChunks");
        Assert.Equal(MaterialChunksTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(18, await HistoryCountAsync(connectionString));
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
            + "VALUES ('Feed', 'src-333333333333', 'Rss', 'https://example.test/feed', NULL, true, now(), now()), "
            + "('Board', 'src-444444444444', 'JustJoinIt', 'https://example.test/api', 'remote ok', false, now(), now());");
        await ExecuteAsync(
            connectionString,
            "UPDATE offer_sources SET last_run_at = now(), last_status = 'Succeeded', offers_read = 3 WHERE archive_key = 'src-444444444444';");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Fictional CV chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5,0.25}}', now()), "
            + $"('Material', 1, 0, 'Fictional material chunk.', '{new string('b', 64)}', 'test/embedding-model', '{{0.125}}', now());");
        var rowsBefore = await EveryRowWithoutSourceCriteriaAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddSourceCriteria");

        Assert.Equal(SourceCriteriaTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(19, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutSourceCriteriaAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaBefore, schemaAfter.Where(c => !SourceCriteriaColumns.Contains(c)).ToList());
        Assert.Equal(SourceCriteriaColumns.Order(StringComparer.Ordinal), schemaAfter.Except(schemaBefore).Order(StringComparer.Ordinal));
        Assert.Equal(["null null", "null null"], await RowsAsync(connectionString,
            "SELECT coalesce(criteria::text, 'null') || ' ' || coalesce(run_requested_at::text, 'null') FROM offer_sources ORDER BY id"));
        Assert.Equal(["null"], await RowsAsync(connectionString, "SELECT coalesce(criteria_marks::text, 'null') FROM digest_items"));
        Assert.Equal(0L, await CriteriaCheckCountAsync(connectionString));

        await ExecuteAsync(
            connectionString,
            """UPDATE offer_sources SET criteria = '{"criteria": [{"id": "c1"}]}', run_requested_at = now() WHERE archive_key = 'src-444444444444';""");
        await ExecuteAsync(connectionString, """UPDATE digest_items SET criteria_marks = '[{"description": "Remote", "mark": "uncertain"}]';""");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_criteria_checks (raw_offer_id, content_hash, outcome, verdicts, reason_code, cost_usd, checked_at) "
            + """VALUES (1, repeat('a', 64), 'Dropped', '[{"criterion": "c1", "verdict": "fails", "probability": 0.9}]', 'fails', 0.00004, now());""");
        Assert.Equal(1L, await CriteriaCheckCountAsync(connectionString));

        await MigrateToAsync(connectionString, "AddMaterialChunks");

        Assert.Equal(MaterialChunksTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(18, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutSourceCriteriaAsync(connectionString));

        await MigrateToAsync(connectionString, "AddSourceCriteria");

        Assert.Equal(SourceCriteriaTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(19, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutSourceCriteriaAsync(connectionString));
        Assert.Equal(["null null", "null null"], await RowsAsync(connectionString,
            "SELECT coalesce(criteria::text, 'null') || ' ' || coalesce(run_requested_at::text, 'null') FROM offer_sources ORDER BY id"));
        Assert.Equal(["null"], await RowsAsync(connectionString, "SELECT coalesce(criteria_marks::text, 'null') FROM digest_items"));
        Assert.Equal(0L, await CriteriaCheckCountAsync(connectionString));
    }

    /// <summary>Every column of every row of the eighteen tables AddSourceCriteria must keep, minus the columns it adds.</summary>
    private static async Task<List<string>> EveryRowWithoutSourceCriteriaAsync(string connectionString)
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
            UNION ALL SELECT 'item ' || (to_jsonb(i) - 'criteria_marks')::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || to_jsonb(v)::text FROM owner_cv v
            UNION ALL SELECT 'cv_version ' || to_jsonb(cv)::text FROM cv_versions cv
            UNION ALL SELECT 'material ' || to_jsonb(mat)::text FROM owner_material mat
            UNION ALL SELECT 'chunk ' || to_jsonb(ch)::text FROM material_chunks ch
            UNION ALL SELECT 'source ' || (to_jsonb(os) - 'criteria' - 'run_requested_at')::text FROM offer_sources os
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(24, rows.Count);
        return rows;
    }

    private static async Task<long> CriteriaCheckCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM offer_criteria_checks", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    // ---- #72: AddPipelineSchedulerLastRun adds and drops only last_run_started_at -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddPipelineSchedulerLastRunDropsOnlyItsColumnAndKeepsEveryRow()
    {
        // Scoped to its own target schema: the database starts at AddPgvectorStorage, the migration before it.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPgvectorStorage");
        Assert.Equal(13, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true;");
        var schemaBefore = await SchemaColumnsAsync(connectionString);
        var rowsBefore = await EveryRowBeforeLastRunAsync(connectionString);

        await MigrateToAsync(connectionString, "AddPipelineSchedulerLastRun");

        Assert.Equal(14, await HistoryCountAsync(connectionString));
        Assert.Equal(["1 True"], await SchedulerRowsAsync(connectionString));
        // Expand-only: the new column starts null for the seeded row, and every earlier row is unchanged.
        Assert.Equal(["null"], await RowsAsync(connectionString,
            "SELECT COALESCE(last_run_started_at::text, 'null') FROM pipeline_scheduler WHERE id = 1"));
        Assert.Equal(rowsBefore, await EveryRowBeforeLastRunAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPgvectorStorage");

        Assert.Equal(13, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeLastRunAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPipelineSchedulerLastRun");

        Assert.Equal(14, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeLastRunAsync(connectionString));
    }

    /// <summary>
    /// Every column of every row of all fourteen tables at AddPgvectorStorage, the profile embedding included,
    /// minus the scheduler's last-run column, so the same snapshot compares the state before Up, after Down
    /// and after Up again.
    /// </summary>
    private static async Task<List<string>> EveryRowBeforeLastRunAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || (to_jsonb(o) - 'search_vector')::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || (to_jsonb(m) - 'embedding')::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || (to_jsonb(ps) - 'last_run_started_at')::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(17, rows.Count);
        return rows;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondPipelineSchedulerRowIsRejectedByTheSingleRowCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(connectionString, "INSERT INTO pipeline_scheduler (id, paused, updated_at) VALUES (2, false, now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    private static async Task<List<string>> SchedulerRowsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        // Projected, not the whole entity: this reads schemas from before last_run_started_at existed too.
        return (await context.PipelineSchedulers.AsNoTracking().OrderBy(s => s.Id).Select(s => new { s.Id, s.Paused }).ToListAsync())
            .Select(s => $"{s.Id} {s.Paused}")
            .ToList();
    }

    private static async Task<long> CostApprovalCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM cost_approvals", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>Every column of every digest_feedback row (item, vote and recorded_at), so any rewrite shows.</summary>
    private static async Task<List<string>> FeedbackRowSnapshotAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_jsonb(f)::text FROM digest_feedback f ORDER BY digest_item_id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
