using System.Net;
using System.Net.Sockets;
using JobRadar.Api.Tests.Support;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace JobRadar.Worker.Tests;

/// <summary>Redirects the process-wide console, so no other test may run alongside.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCaptureGroup
{
    public const string Name = "Console capture";
}

/// <summary>One Postgres container for the migrate command tests; each test uses its own database.</summary>
public sealed class MigratePostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(JobRadar.Api.Tests.Support.PostgresImage.Name).Build();
    private readonly Lazy<Task> _started;

    public MigratePostgresFixture() => _started = new Lazy<Task>(() => _container.StartAsync());

    /// <summary>A superuser connection string to the container's default database.</summary>
    public async Task<string> GetAdminConnectionStringAsync()
    {
        await _started.Value;
        return _container.GetConnectionString();
    }

    /// <summary>Creates a new empty database and returns a superuser connection string to it.</summary>
    public async Task<string> CreateEmptyDatabaseAsync()
    {
        var admin = await GetAdminConnectionStringAsync();
        var name = $"migrate_{Guid.NewGuid():N}";
        await ExecuteAsync(admin, $"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
    }

    public static async Task ExecuteAsync(string connectionString, params string[] statements)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection);
        foreach (var statement in statements)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
        }

        await batch.ExecuteNonQueryAsync();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[Collection(ConsoleCaptureGroup.Name)]
public sealed class MigrateCommandTests(MigratePostgresFixture postgres) : IClassFixture<MigratePostgresFixture>
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrateOnAnEmptyDatabaseExitsZeroAndCreatesEveryTableOfTheModelWithOneHistoryEntryPerMigration()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();

        var password = new NpgsqlConnectionStringBuilder(connectionString).Password;
        Assert.False(string.IsNullOrEmpty(password), "the fixture's connection string carries no password to look for");

        var run = await RunMigrateAsync(connectionString);

        Assert.Equal(0, run.ExitCode);
        var (tables, migrations) = ThisBuild();
        Assert.NotEmpty(tables);
        Assert.NotEmpty(migrations);
        Assert.Equal(tables, await AppTablesAsync(connectionString));
        Assert.Equal(migrations, await HistoryAsync(connectionString));
        var migrated = Assert.Single(run.Logs, e => e.Level == LogLevel.Information && e.Category.EndsWith("MigrateCommand", StringComparison.Ordinal));
        Assert.StartsWith("Database migrated", migrated.Message, StringComparison.Ordinal);
        Assert.Contains($"; {migrations.Count} migration(s) applied", migrated.Message, StringComparison.Ordinal);
        AssertNoPassword(run, password);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrateOnAnAlreadyMigratedDatabaseExitsZeroAndChangesNothing()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        var password = new NpgsqlConnectionStringBuilder(connectionString).Password;
        Assert.False(string.IsNullOrEmpty(password), "the fixture's connection string carries no password to look for");
        var first = await RunMigrateAsync(connectionString);
        Assert.Equal(0, first.ExitCode);
        AssertNoPassword(first, password);
        var before = await SchemaSnapshotAsync(connectionString);
        var historyBefore = await HistoryRowsAsync(connectionString);

        var run = await RunMigrateAsync(connectionString);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(before, await SchemaSnapshotAsync(connectionString));
        Assert.NotEmpty(before);
        Assert.Equal(ThisBuild().Migrations.Count, historyBefore.Count);
        Assert.Contains(before, line => line.StartsWith("column pipeline_scheduler.", StringComparison.Ordinal));
        var repeat = Assert.Single(run.Logs, e => e.Level == LogLevel.Information && e.Category.EndsWith("MigrateCommand", StringComparison.Ordinal));
        Assert.Contains("0 migration(s) applied", repeat.Message, StringComparison.Ordinal);
        Assert.Contains(before, line => line.StartsWith("column digest_items.", StringComparison.Ordinal));
        Assert.Contains(before, line => line.StartsWith("column digest_feedback.", StringComparison.Ordinal));
        Assert.Equal(historyBefore, await HistoryRowsAsync(connectionString));
        AssertNoPassword(run, password);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrateAgainstAnUnreachableHostExitsNonZeroWithAnErrorLogAndNoPassword()
    {
        var password = $"pw-{Guid.NewGuid():N}";
        var connectionString = $"Host=127.0.0.1;Port={FreeLocalPort()};Username=jobradar;Password={password};Database=jobradar;Timeout=5";

        var run = await RunMigrateAsync(connectionString);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(run.Logs, e => e.Level == LogLevel.Error);
        AssertNoPassword(run, password);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrateAsARoleWithoutCreateOnTheSchemaExitsNonZeroAndAppliesNothing()
    {
        var adminConnectionString = await postgres.CreateEmptyDatabaseAsync();
        var database = new NpgsqlConnectionStringBuilder(adminConnectionString).Database;
        var role = $"limited_{Guid.NewGuid():N}";
        var password = $"pw-{Guid.NewGuid():N}";
        await MigratePostgresFixture.ExecuteAsync(
            adminConnectionString,
            $"CREATE ROLE \"{role}\" LOGIN PASSWORD '{password}'",
            $"GRANT CONNECT ON DATABASE \"{database}\" TO \"{role}\"",
            "REVOKE CREATE ON SCHEMA public FROM PUBLIC",
            $"REVOKE CREATE ON SCHEMA public FROM \"{role}\"");
        var limitedConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Username = role,
            Password = password,
        }.ConnectionString;

        var run = await RunMigrateAsync(limitedConnectionString);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(run.Logs, e => e.Level == LogLevel.Error);
        Assert.Empty(await AppTablesAsync(adminConnectionString));
        Assert.Empty(await HistoryAsync(adminConnectionString));
        AssertNoPassword(run, password);
    }

    private sealed record MigrateRun(int ExitCode, IReadOnlyCollection<CapturedLogEntry> Logs, string StdOut, string StdErr);

    private static async Task<MigrateRun> RunMigrateAsync(string connectionString)
    {
        var logs = new CollectingLoggerProvider();
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        int exitCode;
        try
        {
            exitCode = await WorkerHost.RunAsync(["migrate"], builder =>
            {
                builder.Configuration["ConnectionStrings:JobRadar"] = connectionString;
                builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
            });
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        return new MigrateRun(exitCode, logs.Entries, stdout.ToString(), stderr.ToString());
    }

    private static void AssertNoPassword(MigrateRun run, string password)
    {
        Assert.DoesNotContain(password, run.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain(password, run.StdErr, StringComparison.Ordinal);
        Assert.All(run.Logs, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(password, text, StringComparison.Ordinal)));
    }

    /// <summary>
    /// The tables this build's EF model maps and the ids of its migrations, so a new migration needs no edit here.
    /// <c>MigrationReversibilityTests</c> names the tables and fails when the model and the migrations differ.
    /// </summary>
    private static (List<string> Tables, List<string> Migrations) ThisBuild()
    {
        using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
        var tables = context.Model.GetEntityTypes().Select(e => e.GetTableName()).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToList();
        return (tables, context.Database.GetMigrations().ToList());
    }

    /// <summary>Every table in the public schema except EF's own migration history.</summary>
    private static async Task<List<string>> AppTablesAsync(string connectionString)
    {
        var tables = await QueryStringsAsync(
            connectionString,
            connection => new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory'", connection));
        return [.. tables.Order(StringComparer.Ordinal)];
    }

    private static async Task<List<string>> HistoryAsync(string connectionString)
    {
        var exists = await QueryStringsAsync(
            connectionString,
            connection => new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '__EFMigrationsHistory'", connection));
        return exists.Count == 0
            ? []
            : await QueryStringsAsync(
                connectionString,
                connection => new NpgsqlCommand("SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"", connection));
    }

    /// <summary>Every column of every migration history row with its row version (<c>xmin</c>), so a rewrite shows.</summary>
    private static Task<List<string>> HistoryRowsAsync(string connectionString) => QueryStringsAsync(
        connectionString,
        connection => new NpgsqlCommand(
            "SELECT h.xmin::text || ' ' || to_jsonb(h)::text FROM \"__EFMigrationsHistory\" h ORDER BY \"MigrationId\"",
            connection));

    private static Task<List<string>> SchemaSnapshotAsync(string connectionString) => QueryStringsAsync(
        connectionString,
        connection => new NpgsqlCommand(
        """
        SELECT 'column ' || table_name || '.' || column_name || ' ' || data_type || ' ' || is_nullable || ' ' || coalesce(column_default, '')
          FROM information_schema.columns WHERE table_schema = 'public'
        UNION ALL
        SELECT 'index ' || indexname || ' ' || indexdef FROM pg_indexes WHERE schemaname = 'public'
        UNION ALL
        SELECT 'constraint ' || c.conrelid::regclass::text || ' ' || c.conname || ' ' || pg_get_constraintdef(c.oid)
          FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = 'public'
        ORDER BY 1
        """,
        connection));

    private static async Task<List<string>> QueryStringsAsync(string connectionString, Func<NpgsqlConnection, NpgsqlCommand> createCommand)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = createCommand(connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static int FreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
