using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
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
    // ---- #290 AC1–AC4, AC7: AddSourceFilters turns board-source filters into saved filters and reverts cleanly ----

    private const string SameSentence = "Remote .NET, B2B";

    private static readonly string[] SourceFilterColumns = ["id int8 NO", "name varchar NO", "sentence text NO", "criteria jsonb NO", "created_at timestamptz NO", "updated_at timestamptz NO"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddSourceFiltersMergesBoardSourcesWithTheSameFilterAndRevertsWithNoDataLost()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddAppSettings");
        Assert.Equal(AppSettingsTables, await AllAppTablesAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        var justJoinIt = await InsertSourceAsync(connectionString, "JJ remote", "src-aaaaaaaaaaa1", "JustJoinIt", SameSentence,
            """{"criteria": [{"id": "c1", "kind": "Skill", "description": ".NET", "salary": null, "boardField": {"name": "categories", "value": "net", "coversFully": true}}, {"id": "c2", "kind": "Contract", "description": "B2B", "salary": null, "boardField": null}]}""");
        var noFluff = await InsertSourceAsync(connectionString, "NFJ remote", "src-aaaaaaaaaaa2", "NoFluffJobs", SameSentence,
            """{"criteria": [{"id": "c1", "kind": "Skill", "description": ".NET", "salary": null, "boardField": {"name": "technology", "value": ".net", "coversFully": false}}, {"id": "c2", "kind": "Contract", "description": "B2B", "salary": null, "boardField": {"name": "employment", "value": "b2b", "coversFully": true}}]}""");
        var other = await InsertSourceAsync(connectionString, "JJ python", "src-aaaaaaaaaaa3", "JustJoinIt", "Python in Kraków",
            """{"criteria": [{"id": "c1", "kind": "Skill", "description": "Python", "salary": null, "boardField": null}]}""");
        var rss = await InsertSourceAsync(connectionString, "Feed", "src-aaaaaaaaaaa4", "Rss", SameSentence,
            """{"criteria": [{"id": "c1", "kind": "Skill", "description": ".NET", "salary": null, "boardField": null}]}""");
        var noFilter = await InsertSourceAsync(connectionString, "JJ all", "src-aaaaaaaaaaa5", "JustJoinIt", null,
            """{"criteria": [{"id": "c1", "kind": "Skill", "description": ".NET", "salary": null, "boardField": null}]}""");
        var noCriteria = await InsertSourceAsync(connectionString, "NFJ plain", "src-aaaaaaaaaaa6", "NoFluffJobs", SameSentence, null);
        var rowsBefore = await EveryRowBeforeSourceFiltersAsync(connectionString);
        var sourcesBefore = await RowsAsync(connectionString, "SELECT to_jsonb(s)::text FROM offer_sources s ORDER BY id");
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddSourceFilters");

        // AC1: two saved filters, named by their lowest source id, with the sources' sentence and criteria minus board fields.
        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(SourceFilterColumns, await RowsAsync(connectionString,
            "SELECT column_name || ' ' || udt_name || ' ' || is_nullable FROM information_schema.columns "
            + "WHERE table_schema = 'public' AND table_name = 'source_filters' ORDER BY ordinal_position"));
        await AssertTwoSavedFiltersAsync(connectionString, justJoinIt, noFluff, other);
        // AC3: the RSS source and the board sources without a filter or criteria point to none.
        foreach (var id in new[] { rss, noFilter, noCriteria })
        {
            Assert.Equal(["null"], await RowsAsync(connectionString, $"SELECT coalesce(filter_id::text, 'null') FROM offer_sources WHERE id = {id}"));
        }

        // AC2: every source row is unchanged apart from filter_id.
        Assert.Equal(sourcesBefore, await RowsAsync(connectionString, "SELECT (to_jsonb(s) - 'filter_id')::text FROM offer_sources s ORDER BY id"));
        Assert.Equal(rowsBefore, await EveryRowBeforeSourceFiltersAsync(connectionString, withoutFilterId: true));

        // AC7: a saved filter a source uses can't be deleted in SQL.
        var restricted = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connectionString, "DELETE FROM source_filters;"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, restricted.SqlState);

        // AC4: Down drops only filter_id and source_filters; every other row and the schema are as before Up.
        await MigrateToAsync(connectionString, "AddAppSettings");

        Assert.Equal(AppSettingsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeSourceFiltersAsync(connectionString));
        Assert.Equal(sourcesBefore, await RowsAsync(connectionString, "SELECT to_jsonb(s)::text FROM offer_sources s ORDER BY id"));

        await MigrateToAsync(connectionString, "AddSourceFilters");

        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(22, await HistoryCountAsync(connectionString));
        await AssertTwoSavedFiltersAsync(connectionString, justJoinIt, noFluff, other);
        Assert.Equal(rowsBefore, await EveryRowBeforeSourceFiltersAsync(connectionString, withoutFilterId: true));
    }

    // ---- #263 AC7: AddBoardReadPlan adds and drops only offer_sources.read_plan ----

    private const string ReadPlanColumn = "offer_sources.read_plan jsonb YES ";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddBoardReadPlanDropsOnlyItsColumnAndKeepsEveryRow()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddSourceFilters");
        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(22, await HistoryCountAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await InsertSourceAsync(connectionString, "Feed", "src-ccccccccccc1", "Rss", null, null);
        await InsertSourceAsync(connectionString, "JJ remote", "src-ccccccccccc2", "JustJoinIt", SameSentence, """{"criteria": [{"id": "c1"}]}""");
        await InsertSourceAsync(connectionString, "NFJ remote", "src-ccccccccccc3", "NoFluffJobs", SameSentence, null);
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString, "UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters) WHERE kind = 'JustJoinIt';");
        var rowsBefore = await EveryRowOfEveryTableAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddBoardReadPlan");

        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(23, await HistoryCountAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal([ReadPlanColumn], schemaAfter.Except(schemaBefore));
        Assert.Equal(schemaBefore, schemaAfter.Where(c => c != ReadPlanColumn).ToList());
        Assert.Equal(rowsBefore, await EveryRowOfEveryTableAsync(connectionString, withoutReadPlan: true));
        Assert.Equal(["null", "null", "null"], await RowsAsync(connectionString, "SELECT coalesce(read_plan::text, 'null') FROM offer_sources ORDER BY id"));

        await MigrateToAsync(connectionString, "AddSourceFilters");

        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(22, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowOfEveryTableAsync(connectionString));

        await MigrateToAsync(connectionString, "AddBoardReadPlan");

        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(23, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaAfter, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowOfEveryTableAsync(connectionString, withoutReadPlan: true));
    }

    /// <summary>Every column of every row of every table, read from the catalog; offer_sources' read_plan is left out when asked.</summary>
    private static async Task<List<string>> EveryRowOfEveryTableAsync(string connectionString, bool withoutReadPlan = false)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name <> '__EFMigrationsHistory' ORDER BY table_name");
        Assert.Equal(SourceFiltersTables, tables);
        var queries = tables.Select(t => t == "offer_sources" && withoutReadPlan
            ? $"SELECT '{t} ' || (to_jsonb(x) - 'read_plan')::text FROM {t} x"
            : $"SELECT '{t} ' || to_jsonb(x)::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASavedFilterThatASourceUsesCannotBeDeletedInSql()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (id, name, sentence, criteria, created_at, updated_at) VALUES (7, 'Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, filter_id) "
            + "VALUES ('Board', 'src-bbbbbbbbbbb1', 'JustJoinIt', 'https://example.test/api', 'Remote', true, now(), now(), 7);");

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connectionString, "DELETE FROM source_filters WHERE id = 7;"));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal(["1"], await RowsAsync(connectionString, "SELECT count(*)::text FROM source_filters"));
    }

    private static async Task AssertTwoSavedFiltersAsync(string connectionString, long justJoinIt, long noFluff, long other)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var filters = await context.SourceFilters.AsNoTracking().OrderBy(f => f.Name).ToListAsync();
        Assert.Equal(["Filter 1", "Filter 2"], filters.Select(f => f.Name));
        var shared = filters[0];
        var single = filters[1];
        Assert.Equal(SameSentence, shared.Sentence);
        Assert.Equal(
            new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET"), new SourceCriterion("c2", SourceCriterionKind.Contract, "B2B")]),
            SourceCriteria.FromJson(shared.Criteria));
        Assert.Equal("Python in Kraków", single.Sentence);
        Assert.Equal(new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, "Python")]), SourceCriteria.FromJson(single.Criteria));
        // Read in SQL: the database is at AddSourceFilters, older than the context's model of offer_sources.
        Assert.Equal(
            [$"{justJoinIt} {shared.Id}", $"{noFluff} {shared.Id}", $"{other} {single.Id}"],
            await RowsAsync(connectionString, $"SELECT id || ' ' || filter_id FROM offer_sources WHERE id IN ({justJoinIt}, {noFluff}, {other}) ORDER BY id"));
    }

    private static async Task<long> InsertSourceAsync(string connectionString, string name, string archiveKey, string kind, string? filter, string? criteria)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, last_run_at, last_status, offers_read, failure_reason, criteria, run_requested_at) "
            + "VALUES (@name, @key, @kind, 'https://example.test/api', @filter, true, now() - interval '2 days', now() - interval '1 day', now(), 'Failed', 3, 'http_error', @criteria::jsonb, now()) RETURNING id",
            connection);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("key", archiveKey);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("filter", (object?)filter ?? DBNull.Value);
        command.Parameters.AddWithValue("criteria", (object?)criteria ?? DBNull.Value);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>A row in every table AddAppSettings leaves, so Up and Down can be shown to keep them.</summary>
    private static async Task SeedEveryTableBeforeSourceFiltersAsync(string connectionString)
    {
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now();");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Fictional CV chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5,0.25}}', now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_criteria_checks (raw_offer_id, content_hash, outcome, verdicts, reason_code, cost_usd, checked_at) "
            + """VALUES (1, repeat('a', 64), 'Dropped', '[{"criterion": "c1", "verdict": "fails", "probability": 0.9}]', 'fails', 0.00004, now());""");
        await ExecuteAsync(connectionString, "INSERT INTO app_settings (id, language, updated_at) VALUES (1, 'en', now());");
    }

    /// <summary>
    /// Every column of every row of every table but source_filters, read from the catalog so no table AddSourceFilters
    /// must keep is missed. offer_sources' filter_id is left out when asked.
    /// </summary>
    private static async Task<List<string>> EveryRowBeforeSourceFiltersAsync(string connectionString, bool withoutFilterId = false)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name NOT IN ('__EFMigrationsHistory', 'source_filters') ORDER BY table_name");
        Assert.Equal(AppSettingsTables, tables);
        var queries = tables.Select(t => t == "offer_sources" && withoutFilterId
            ? $"SELECT '{t} ' || (to_jsonb(x) - 'filter_id')::text FROM {t} x"
            : $"SELECT '{t} ' || to_jsonb(x)::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    // ---- #297 AC13: AddApplicationHelperSubmits adds and drops only its table and the approval's allowance column ----

    private static readonly string[] ApplicationHelperColumns =
    [
        "application_helper_submits.id int8 NO ",
        "application_helper_submits.submitted_at timestamptz NO ",
        "cost_approvals.application_helper_submits_per_month int8 YES ",
    ];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddApplicationHelperSubmitsDropsOnlyItsTableAndColumnAndReapplyingRecreatesThemEmpty()
    {
        // Seed the predecessor (AddRawOfferNotFullyRead) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddRawOfferNotFullyRead");
        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(24, await HistoryCountAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await InsertSourceAsync(connectionString, "JJ remote", "src-aaaaaaaaaaa1", "JustJoinIt", SameSentence, """{"criteria": []}""");
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString, "UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters);");
        var rowsBefore = await EveryRowWithoutHelperAllowanceAsync(connectionString, SourceFiltersTables);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddApplicationHelperSubmits");

        Assert.Equal(HelperSubmitsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(25, await HistoryCountAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaBefore, schemaAfter.Where(c => !ApplicationHelperColumns.Contains(c)).ToList());
        Assert.Equal(ApplicationHelperColumns.Order(StringComparer.Ordinal), schemaAfter.Except(schemaBefore).Order(StringComparer.Ordinal));
        Assert.Equal(rowsBefore, await EveryRowWithoutHelperAllowanceAsync(connectionString, SourceFiltersTables));
        Assert.Equal(["null"], await RowsAsync(connectionString, "SELECT coalesce(application_helper_submits_per_month::text, 'null') FROM cost_approvals"));
        await ExecuteAsync(connectionString, "UPDATE cost_approvals SET application_helper_submits_per_month = 40;");
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at) VALUES (now());");

        await MigrateToAsync(connectionString, "AddRawOfferNotFullyRead");

        Assert.Equal(SourceFiltersTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(24, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutHelperAllowanceAsync(connectionString, SourceFiltersTables));

        await MigrateToAsync(connectionString, "AddApplicationHelperSubmits");

        Assert.Equal(HelperSubmitsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(25, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutHelperAllowanceAsync(connectionString, SourceFiltersTables));
        Assert.Equal(["null"], await RowsAsync(connectionString, "SELECT coalesce(application_helper_submits_per_month::text, 'null') FROM cost_approvals"));
        Assert.Equal(["0"], await RowsAsync(connectionString, "SELECT count(*)::text FROM application_helper_submits"));
    }

    /// <summary>
    /// Every column of every row of every table AddRawOfferNotFullyRead leaves, read from the catalog, minus the approvals'
    /// helper allowance column.
    /// </summary>
    private static async Task<List<string>> EveryRowWithoutHelperAllowanceAsync(string connectionString, string[] expectedTables)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name NOT IN ('__EFMigrationsHistory', 'application_helper_submits') ORDER BY table_name");
        Assert.Equal(expectedTables, tables);
        var queries = tables.Select(t => $"SELECT '{t} ' || (to_jsonb(x) - 'application_helper_submits_per_month')::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    // ---- #299 AC9: AddMarketAndSourceFilterAllowances adds and drops only the approval's two allowance columns ----

    private static readonly string[] MarketAndSourceFilterColumns =
    [
        "cost_approvals.market_questions_per_month int8 YES ",
        "cost_approvals.source_filter_calls_per_month int8 YES ",
    ];

    private const string AllowancesQuery =
        "SELECT coalesce(market_questions_per_month::text, 'null') || ' ' || coalesce(source_filter_calls_per_month::text, 'null') FROM cost_approvals";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddMarketAndSourceFilterAllowancesDropsOnlyItsTwoColumnsAndReapplyingRecreatesThemNull()
    {
        // Seed the predecessor (AddCvTailoringAttempts) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCvTailoringAttempts");
        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(26, await HistoryCountAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await InsertSourceAsync(connectionString, "JJ remote", "src-aaaaaaaaaaa1", "JustJoinIt", SameSentence, """{"criteria": []}""");
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString, "UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters);");
        await ExecuteAsync(connectionString, "UPDATE cost_approvals SET application_helper_submits_per_month = 40;");
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at) VALUES (now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at) VALUES (1, '00000000-0000-0000-0000-000000000001', 1, now());");
        var rowsBefore = await EveryRowWithoutMarketAndSourceFilterAllowancesAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddMarketAndSourceFilterAllowances");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(27, await HistoryCountAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaBefore, schemaAfter.Where(c => !MarketAndSourceFilterColumns.Contains(c)).ToList());
        Assert.Equal(MarketAndSourceFilterColumns.Order(StringComparer.Ordinal), schemaAfter.Except(schemaBefore).Order(StringComparer.Ordinal));
        Assert.Equal(rowsBefore, await EveryRowWithoutMarketAndSourceFilterAllowancesAsync(connectionString));
        Assert.Equal(["null null"], await RowsAsync(connectionString, AllowancesQuery));
        await ExecuteAsync(connectionString, "UPDATE cost_approvals SET market_questions_per_month = 30, source_filter_calls_per_month = 70;");

        await MigrateToAsync(connectionString, "AddCvTailoringAttempts");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(26, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutMarketAndSourceFilterAllowancesAsync(connectionString));

        await MigrateToAsync(connectionString, "AddMarketAndSourceFilterAllowances");

        Assert.Equal(27, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaAfter, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutMarketAndSourceFilterAllowancesAsync(connectionString));
        Assert.Equal(["null null"], await RowsAsync(connectionString, AllowancesQuery));
    }

    /// <summary>Every column of every row of every table, minus the approvals' market and source-filter allowance columns.</summary>
    private static async Task<List<string>> EveryRowWithoutMarketAndSourceFilterAllowancesAsync(string connectionString)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name <> '__EFMigrationsHistory' ORDER BY table_name");
        Assert.Equal(LatestTables, tables);
        var queries = tables.Select(t => $"SELECT '{t} ' || (to_jsonb(x) - 'market_questions_per_month' - 'source_filter_calls_per_month')::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    // ---- #300: AddUsageKind adds and drops only application_helper_submits.kind ------------------------------------

    private const string UsageKindColumn = "application_helper_submits.kind text NO 'application_helper'::text";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddUsageKindDropsOnlyTheKindColumnAndExistingUsesBecomeApplicationHelperUses()
    {
        // Seed the predecessor (AddMarketAndSourceFilterAllowances) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddMarketAndSourceFilterAllowances");
        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(27, await HistoryCountAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await InsertSourceAsync(connectionString, "JJ remote", "src-aaaaaaaaaaa1", "JustJoinIt", SameSentence, """{"criteria": []}""");
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString, "UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters);");
        await ExecuteAsync(connectionString,
            "UPDATE cost_approvals SET application_helper_submits_per_month = 40, market_questions_per_month = 30, source_filter_calls_per_month = 70;");
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at) VALUES (now()), (now() - interval '2 days');");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at) VALUES (1, '00000000-0000-0000-0000-000000000001', 1, now());");
        var rowsBefore = await EveryRowWithoutUsageKindAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddUsageKind");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(28, await HistoryCountAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaBefore, schemaAfter.Where(c => c != UsageKindColumn).ToList());
        Assert.Equal([UsageKindColumn], schemaAfter.Except(schemaBefore));
        Assert.Equal(rowsBefore, await EveryRowWithoutUsageKindAsync(connectionString));
        Assert.Equal(["application_helper", "application_helper"], await RowsAsync(connectionString, "SELECT kind FROM application_helper_submits ORDER BY id"));
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at, kind) VALUES (now(), 'market_question');");

        await MigrateToAsync(connectionString, "AddMarketAndSourceFilterAllowances");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(27, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(3, (await RowsAsync(connectionString, "SELECT id::text FROM application_helper_submits")).Count);
        await ExecuteAsync(connectionString, "DELETE FROM application_helper_submits WHERE id = (SELECT max(id) FROM application_helper_submits);");
        Assert.Equal(rowsBefore, await EveryRowWithoutUsageKindAsync(connectionString));

        await MigrateToAsync(connectionString, "AddUsageKind");

        Assert.Equal(28, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaAfter, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutUsageKindAsync(connectionString));
        Assert.Equal(["application_helper", "application_helper"], await RowsAsync(connectionString, "SELECT kind FROM application_helper_submits ORDER BY id"));
    }

    /// <summary>Every column of every row of every table, minus application_helper_submits.kind.</summary>
    private static async Task<List<string>> EveryRowWithoutUsageKindAsync(string connectionString)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name <> '__EFMigrationsHistory' ORDER BY table_name");
        Assert.Equal(LatestTables, tables);
        var queries = tables.Select(t => t == "application_helper_submits"
            ? $"SELECT '{t} ' || (to_jsonb(x) - 'kind')::text FROM {t} x"
            : $"SELECT '{t} ' || to_jsonb(x)::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    // ---- #368 AC1: AddSourceRunProgress adds and drops only the seven offer_sources run-progress columns --------------

    private static readonly string[] RunProgressColumns =
    [
        "offer_sources.run_stage varchar YES ",
        "offer_sources.run_started_at timestamptz YES ",
        "offer_sources.progress_updated_at timestamptz YES ",
        "offer_sources.pages_scanned int4 YES ",
        "offer_sources.pages_total int4 YES ",
        "offer_sources.offers_scanned int4 YES ",
        "offer_sources.offers_saved int4 YES ",
    ];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddSourceRunProgressDropsOnlyTheRunProgressColumnsAndKeepsEveryRow()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddUsageKind");
        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(28, await HistoryCountAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await InsertSourceAsync(connectionString, "JJ remote", "src-aaaaaaaaaaa1", "JustJoinIt", SameSentence, """{"criteria": []}""");
        await InsertSourceAsync(connectionString, "NFJ plain", "src-aaaaaaaaaaa2", "NoFluffJobs", null, null);
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString,
            "UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters), last_run_at = now(), last_status = 'Failed', "
            + "offers_read = 3, failure_reason = 'http_error', run_requested_at = now() WHERE archive_key = 'src-aaaaaaaaaaa1';");
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at, kind) VALUES (now(), 'market_question');");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at) VALUES (1, '00000000-0000-0000-0000-000000000001', 1, now());");
        var rowsBefore = await EveryRowWithoutRunProgressAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddSourceRunProgress");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(29, await HistoryCountAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaBefore, schemaAfter.Where(c => !RunProgressColumns.Contains(c)).ToList());
        Assert.Equal(RunProgressColumns.Order(), schemaAfter.Except(schemaBefore).Order());
        Assert.Equal(rowsBefore, await EveryRowWithoutRunProgressAsync(connectionString));
        await AssertRunProgressNullAsync(connectionString);
        await ExecuteAsync(connectionString,
            "UPDATE offer_sources SET run_stage = 'ingestion', run_started_at = now(), progress_updated_at = now(), pages_scanned = 1, "
            + "pages_total = 2, offers_scanned = 3, offers_saved = 4;");

        await MigrateToAsync(connectionString, "AddUsageKind");

        Assert.Equal(28, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutRunProgressAsync(connectionString));

        await MigrateToAsync(connectionString, "AddSourceRunProgress");

        Assert.Equal(29, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaAfter, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutRunProgressAsync(connectionString));
        await AssertRunProgressNullAsync(connectionString);
    }

    // ---- #423 AC10: AddExtractionRetries adds and drops only offer_extractions.empty_answer_retries -----------------

    private const string ExtractionRetriesColumn = "offer_extractions.empty_answer_retries int4 NO 0";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddExtractionRetriesDropsOnlyTheRetriesColumnAndKeepsEveryRow()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddSourceRunProgress");
        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(29, await HistoryCountAsync(connectionString));
        await SeedEveryTableBeforeSourceFiltersAsync(connectionString);
        await InsertSourceAsync(connectionString, "JJ remote", "src-aaaaaaaaaaa1", "JustJoinIt", SameSentence, """{"criteria": []}""");
        await ExecuteAsync(connectionString,
            """INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', 'Remote', '{"criteria": []}', now(), now());""");
        await ExecuteAsync(connectionString,
            "UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters), run_stage = 'ingestion', run_started_at = now(), pages_scanned = 1;");
        await ExecuteAsync(connectionString, "INSERT INTO application_helper_submits (submitted_at, kind) VALUES (now(), 'market_question');");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at) VALUES (1, '00000000-0000-0000-0000-000000000001', 1, now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO raw_offers (id, source, external_id, fetched_at, payload, content_hash) VALUES (900, 'fixture', 'x-900', now(), 'Made-up offer 900', repeat('e', 64));");
        await ExecuteAsync(connectionString,
            "INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, failure_reason, extracted_at) VALUES (900, repeat('e', 64), 'Failed', 2, 'answer_empty', now());");
        var statuses = await RowsAsync(connectionString, "SELECT DISTINCT status FROM offer_extractions ORDER BY 1");
        Assert.Equal(["Failed", "Succeeded"], statuses);
        var rowsBefore = await EveryRowWithoutExtractionRetriesAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddExtractionRetries");

        Assert.Equal(30, await HistoryCountAsync(connectionString));
        Assert.Equal(CompiledMigrationCount, await HistoryCountAsync(connectionString));
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaBefore, schemaAfter.Where(c => c != ExtractionRetriesColumn).ToList());
        Assert.Equal([ExtractionRetriesColumn], schemaAfter.Except(schemaBefore));
        Assert.Equal(rowsBefore, await EveryRowWithoutExtractionRetriesAsync(connectionString));
        Assert.All(await RowsAsync(connectionString, "SELECT empty_answer_retries::text FROM offer_extractions"), r => Assert.Equal("0", r));
        await ExecuteAsync(connectionString, "UPDATE offer_extractions SET empty_answer_retries = 2;");

        await MigrateToAsync(connectionString, "AddSourceRunProgress");

        Assert.Equal(29, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutExtractionRetriesAsync(connectionString));

        await MigrateToAsync(connectionString, "AddExtractionRetries");

        Assert.Equal(30, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaAfter, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowWithoutExtractionRetriesAsync(connectionString));
        Assert.All(await RowsAsync(connectionString, "SELECT empty_answer_retries::text FROM offer_extractions"), r => Assert.Equal("0", r));
    }

    /// <summary>Every column of every row of every table, minus offer_extractions.empty_answer_retries.</summary>
    private static async Task<List<string>> EveryRowWithoutExtractionRetriesAsync(string connectionString)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name <> '__EFMigrationsHistory' ORDER BY table_name");
        Assert.Equal(LatestTables, tables);
        var queries = tables.Select(t => t == "offer_extractions"
            ? $"SELECT '{t} ' || (to_jsonb(x) - 'empty_answer_retries')::text FROM {t} x"
            : $"SELECT '{t} ' || to_jsonb(x)::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

    private static async Task AssertRunProgressNullAsync(string connectionString)
    {
        var rows = await RowsAsync(connectionString,
            "SELECT (run_stage IS NULL AND run_started_at IS NULL AND progress_updated_at IS NULL AND pages_scanned IS NULL "
            + "AND pages_total IS NULL AND offers_scanned IS NULL AND offers_saved IS NULL)::text FROM offer_sources ORDER BY id");
        Assert.Equal(["true", "true"], rows);
    }

    /// <summary>Every column of every row of every table, minus the seven offer_sources run-progress columns.</summary>
    private static async Task<List<string>> EveryRowWithoutRunProgressAsync(string connectionString)
    {
        var tables = await RowsAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' "
            + "AND table_name <> '__EFMigrationsHistory' ORDER BY table_name");
        Assert.Equal(LatestTables, tables);
        var queries = tables.Select(t => t == "offer_sources"
            ? $"SELECT '{t} ' || (to_jsonb(x) - 'run_stage' - 'run_started_at' - 'progress_updated_at' - 'pages_scanned' - 'pages_total' - 'offers_scanned' - 'offers_saved')::text FROM {t} x"
            : $"SELECT '{t} ' || to_jsonb(x)::text FROM {t} x");
        var rows = await RowsAsync(connectionString, string.Join(" UNION ALL ", queries) + " ORDER BY 1");
        Assert.True(rows.Count > tables.Count, "every table has a seeded row");
        return rows;
    }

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
