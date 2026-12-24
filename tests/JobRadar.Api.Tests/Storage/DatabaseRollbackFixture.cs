using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace JobRadar.Api.Tests.Storage;

/// <summary>
/// A Postgres container with <c>scripts/db-rollback.sh</c> in it, which has the client tools the script needs. Connections
/// are not pooled: the script refuses while any other session is open.
/// </summary>
public sealed class DatabaseRollbackFixture : IAsyncLifetime
{
    private const string Script = "/tmp/db-rollback.sh";
    private const string Seeded = "seeded";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(PostgresImage.Name).Build();
    private readonly Lazy<Task> _started;

    public DatabaseRollbackFixture() => _started = new Lazy<Task>(StartAsync);

    private async Task StartAsync()
    {
        await _container.StartAsync();
        await _container.CopyAsync(Encoding.UTF8.GetBytes((await File.ReadAllTextAsync(ScriptPath())).ReplaceLineEndings("\n")), Script);
        await ExecuteAsync("postgres", $"CREATE DATABASE {Seeded}");
        await MigrateAsync(Seeded);
        await ExecuteAsync(Seeded, Seed.ReplaceLineEndings("\n").Split(";\n"));
    }

    /// <summary>A copy of the seeded database, at the newest migration.</summary>
    public async Task<string> CreateSeededAsync()
    {
        await _started.Value;
        var name = $"rollback_{Guid.NewGuid():N}";
        await ExecuteAsync("postgres", $"CREATE DATABASE {name} TEMPLATE {Seeded}");
        return name;
    }

    public async Task<string> ConnectionStringAsync(string name)
    {
        if (_container.State != DotNet.Testcontainers.Containers.TestcontainersStates.Running)
        {
            await _started.Value;
        }

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name, Pooling = false }.ConnectionString;
    }

    public async Task<NpgsqlConnection> OpenAsync(string name)
    {
        var connection = new NpgsqlConnection(await ConnectionStringAsync(name));
        await connection.OpenAsync();
        return connection;
    }

    public async Task ExecuteAsync(string name, params string[] statements)
    {
        await using var connection = await OpenAsync(name);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var statement in statements)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
        }

        await batch.ExecuteNonQueryAsync();
    }

    /// <summary>The first column of every row.</summary>
    public async Task<IReadOnlyList<string>> RowsAsync(string name, string sql)
    {
        await using var connection = await OpenAsync(name);
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await using var reader = await batch.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    public async Task MigrateAsync(string name)
    {
        await using var context = PostgresContainerFixture.NewContext(await ConnectionStringAsync(name));
        await context.Database.MigrateAsync();
    }

    /// <summary>Every row of every table and every sequence's position, read without the script's own queries.</summary>
    public async Task<IReadOnlyList<string>> ContentAsync(string name)
    {
        var queries = await RowsAsync(name, """
            SELECT format('SELECT %L || to_jsonb(t)::text FROM %I t', table_name || ' ', table_name)
            FROM information_schema.tables WHERE table_schema = 'public'
            UNION ALL
            SELECT format('SELECT %L || last_value || is_called FROM %I', sequencename || ' ', sequencename) FROM pg_sequences WHERE schemaname = 'public'
            """);
        var rows = await RowsAsync(name, string.Join(" UNION ALL ", queries));
        return [.. rows.Order(StringComparer.Ordinal)];
    }

    /// <summary>Reverts to <paramref name="keep"/> and returns the backup directory the script printed.</summary>
    public async Task<string> RevertAsync(string name, string keep)
    {
        var run = await RunRevertAsync(name, keep, name);
        Assert.True(run.ExitCode == 0, run.Output);
        return run.Output.Split('\n').Single(line => line.Contains(" restore ", StringComparison.Ordinal)).Split(" restore ")[1].Trim();
    }

    public Task<(long ExitCode, string Output)> RunRevertAsync(string name, string keep, string typed) =>
        RunRevertSqlAsync(name, RevertScript.Create(keep)!, typed);

    public async Task<(long ExitCode, string Output)> RunRevertSqlAsync(string name, string sql, string typed)
    {
        var file = $"/tmp/{name}.sql";
        await _container.CopyAsync(Encoding.UTF8.GetBytes(sql), file);
        return await RunAsync(name, "revert", file, typed);
    }

    public Task<(long ExitCode, string Output)> RunAsync(string name, string command, string argument, string typed = "") =>
        ShellAsync($"echo '{typed}' | PGUSER={PostgreSqlBuilder.DefaultUsername} PGDATABASE={name} BACKUP_DIR=/tmp/backups bash {Script} {command} '{argument}'");

    public async Task<(long ExitCode, string Output)> ShellAsync(string command)
    {
        var result = await _container.ExecAsync(["bash", "-c", command]);
        return (result.ExitCode ?? -1, result.Stdout + result.Stderr);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    private static string ScriptPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return Path.Combine(dir.FullName, "scripts", "db-rollback.sh");
            }
        }

        throw new InvalidOperationException("JobRadar.slnx not found above the test output directory");
    }

    // Synthetic rows in every table, with text COPY must escape. The deleted digest leaves both digest sequences ahead
    // of max(id): a link to its item was already sent, so its id must never be handed out again.
    private const string Seed = """
        INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash, not_fully_read_since)
          SELECT 'fixture', 'offer-' || n, '2026-12-01T10:00:00Z', E'{"content":"tab\there \\ \\. \nZażółć ' || n || '"}', repeat('a', 64),
            CASE n WHEN 3 THEN timestamptz '2026-12-01T10:00:00Z' END FROM generate_series(1, 3) n;
        INSERT INTO offers (raw_offer_id, title, url, company, seniority, contract_types, work_mode, locations, required_skills, nice_to_have_skills, posted_date, dedup_group_id)
          SELECT id, 'Backend ' || id, 'https://example.com/' || id, CASE id WHEN 1 THEN 'Firma "A", Sp. z o.o.' END, 'Senior', '{B2B}', 'Remote',
            '{Kraków,"Nowy, Sącz"}', '{C#,PostgreSQL}', '{}', '2026-12-01', gen_random_uuid() FROM raw_offers;
        INSERT INTO offer_salary_ranges (offer_id, position, contract_type, min, max, currency, period) VALUES (1, 0, 'B2B', 100.50, 180, 'PLN', 'Hour'), (1, 1, 'UoP', 15000, NULL, 'PLN', 'Month');
        INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, failure_reason, cost_usd, extracted_at, empty_answer_retries)
          VALUES (1, repeat('a', 64), 'Succeeded', 1, NULL, 0.000123, now(), 0), (2, repeat('a', 64), 'Failed', 2, 'answer_empty', NULL, now(), 1);
        INSERT INTO offer_embeddings (offer_id, model, text_hash, vector, embedded_at)
          VALUES (1, 'test/model', repeat('b', 64), (SELECT array_agg((n / 1536.0)::real) FROM generate_series(1, 1536) n), now()), (2, 'test/model', repeat('c', 64), '{0.1,0.2}', now());
        INSERT INTO offer_scores (offer_id, profile_version, content_hash, status, score, reason, gaps, attempts, failure_reason, cost_usd, scored_at)
          VALUES (1, repeat('d', 64), repeat('a', 64), 'Succeeded', 87, E'Good\nmatch', '{Azure}', 1, NULL, 0.01, now()), (2, repeat('d', 64), repeat('a', 64), 'Failed', NULL, NULL, NULL, 2, 'invalid_output', NULL, now());
        INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('d', 64), 1), (now(), repeat('d', 64), 1);
        INSERT INTO digest_items (digest_id, offer_id, position, score, title, company, url, salary_ranges, reason, gaps, criteria_marks)
          VALUES (1, 1, 1, 87, 'Backend 1', 'Firma A', 'https://example.com/1', '[{"min": 100.50}]', E'Good\nmatch', '{Azure}', '[{"description": "Remote", "mark": "uncertain"}]'), (1, 2, 2, 60, NULL, NULL, NULL, NULL, NULL, NULL, NULL), (2, 3, 1, 50, 'Gone', NULL, NULL, NULL, NULL, NULL, NULL);
        DELETE FROM digests WHERE id = 2;
        INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (1, 'Up', now());
        INSERT INTO cost_approvals (environment, assumptions_hash, projected_monthly_usd, warning, breakdown, created_at, expires_at, application_helper_submits_per_month, market_questions_per_month, source_filter_calls_per_month) VALUES ('staging', repeat('e', 64), 12.5, false, '{"ranking": 1}', now(), now() + interval '30 days', 40, 30, 70);
        INSERT INTO owner_profile (id, preferences, hard_filters, version, updated_at) VALUES (1, E'Remote\nonly', '[{"kind": "company"}]', repeat('d', 64), now());
        INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) VALUES (1, '\x00ff5c0a', 'cv.pdf', E'Synthetic\tCV', 'Pdf', 4, repeat('f', 64), now());
        INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Radar', E'Line 1\nLine 2', now()), ('Note', 'Gone', 'x', now());
        DELETE FROM owner_material WHERE title = 'Gone';
        INSERT INTO cv_versions (offer_id, upload_id, status, source_text, result_text, evidence, attempts, failure_reason, queued_at, next_attempt_at)
          SELECT o.id, c.upload_id, 'Ready', 'source', 'result', '["Synthetic"]', 1, 'none', now(), now() FROM offers o, owner_cv c WHERE o.id < 3;
        INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at) SELECT offer_id, upload_id, 1, now() FROM cv_versions;
        INSERT INTO profile_embeddings (profile_version, model, text_hash, embedding, embedded_at) VALUES (repeat('d', 64), 'test/model', repeat('a', 64), '[0.1,0.2,0.3]', now());
        INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, last_run_at, last_status, offers_read, failure_reason, criteria, run_requested_at)
          VALUES ('Feed', 'src-0123456789ab', 'Rss', 'https://example.com/rss', 'dotnet', true, now(), now(), now(), 'Failed', 0, 'http_error', '{"criteria": [{"id": "c1", "text": "Zdalnie\tB2B"}]}', now());
        INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, criteria, read_plan)
          VALUES ('Board', 'src-0123456789ac', 'Board', 'https://board.example.com/', NULL, true, now(), now(), '{"criteria": []}', '{"method": "Feed", "boardHost": "board.example.com", "listingUrlTemplate": "https://board.example.com/feed.xml", "paging": {"start": 1, "step": 1, "maxPages": 1}, "searchOptions": []}');
        INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at)
          VALUES ('Cv', 1, 0, E'Synthetic\tCV', repeat('a', 64), 'test/model', '{0.1,0.2}', now()), ('Material', 1, 0, E'Line 1\nLine 2', repeat('b', 64), 'test/model', '{0.3}', now());
        INSERT INTO offer_criteria_checks (raw_offer_id, content_hash, outcome, verdicts, reason_code, cost_usd, checked_at)
          VALUES (1, repeat('a', 64), 'Dropped', '[{"criterion": "c1", "verdict": "fails", "probability": 0.93}]', 'fails_high_probability', 0.00004, now());
        INSERT INTO app_settings (id, language, updated_at) VALUES (1, 'en', now());
        INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at) VALUES ('Filter 1', E'Zdalnie\tB2B', '{"criteria": [{"id": "c1", "kind": "Contract", "description": "B2B"}]}', now(), now());
        UPDATE offer_sources SET filter_id = (SELECT min(id) FROM source_filters);
        UPDATE offer_sources SET run_stage = 'processing', run_started_at = now(), progress_updated_at = now(), pages_scanned = 3, pages_total = 10, offers_scanned = 42, offers_saved = 5;
        INSERT INTO application_helper_submits (submitted_at, kind) VALUES (now(), 'market_question');
        UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now()
        """;
}
