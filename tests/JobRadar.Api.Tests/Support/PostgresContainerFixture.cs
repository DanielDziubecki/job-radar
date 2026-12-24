using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Testcontainers.PostgreSql;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// The fixture of every test class that needs Postgres. All instances in a test process share one pgvector Postgres
/// container and one migrated template: the container starts on first use, so tests that don't need it (the fast
/// loop) run without Docker, and it is removed when the process ends (Testcontainers' resource reaper), not when a
/// class finishes. Each test still gets its own database.
/// </summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    // max_connections=300: with the pgvector plugin each options build can get its own connection pool, and
    // the parallel test classes together exhaust the server's default 100 ("too many clients already").
    // Test containers only; approved for #115 (Daniel's /pick 1).
    private static readonly PostgreSqlContainer Container = new PostgreSqlBuilder(PostgresImage.Name)
        .WithCommand("-c", "max_connections=300")
        .Build();
    // The database CreateMigratedDatabaseAsync copies. Tests never open it: Postgres refuses to copy a database
    // that has other sessions.
    private const string Template = "template_migrated";
    // Process-wide, so parallel classes start the container once and migrate the template once; a copy waits for
    // the whole build (an unpooled migration, so no session is left on the template).
    private static readonly Lazy<Task> Started = new(() => Container.StartAsync(), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<Task> TemplateBuilt = new(BuildTemplateAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    private static int _templateBuilds;

    // Each instance reads the shared container through these, so callers keep using their class's fixture.
    private readonly PostgreSqlContainer _container = Container;
    private readonly Lazy<Task> _started = Started;
    // The databases this instance created; dropped when its class finishes, so the shared server doesn't fill its disk
    // with every test database of the process.
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _databases = [];

    /// <summary>How many times the template was created and migrated in this process; at most once.</summary>
    internal static int TemplateBuilds => Volatile.Read(ref _templateBuilds);

    public async Task<string> GetConnectionStringAsync()
    {
        await _started.Value;
        return _container.GetConnectionString();
    }

    private static async Task<string> AdminConnectionStringAsync()
    {
        await Started.Value;
        return Container.GetConnectionString();
    }

    /// <summary>Creates a new, empty database in the container and returns its connection string.</summary>
    public async Task<string> CreateEmptyDatabaseAsync()
    {
        var adminConnectionString = await GetConnectionStringAsync();
        var name = $"test_{Guid.NewGuid():N}";
        _databases.Add(name);
        // Each test database gets its own pool and a class runs its tests one after another: idle connections of the
        // finished tests are pruned within seconds, so a class with many tests stays under max_connections.
        var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = name,
            ConnectionIdleLifetime = 2,
            ConnectionPruningInterval = 1,
        }.ConnectionString;
        await using var context = NewContext(connectionString);
        await context.GetService<IRelationalDatabaseCreator>().CreateAsync();
        return connectionString;
    }

    /// <summary>
    /// Creates a new database at the newest migration: a copy of a template that is migrated once per container.
    /// </summary>
    public async Task<string> CreateMigratedDatabaseAsync()
    {
        await TemplateBuilt.Value;
        var adminConnectionString = await GetConnectionStringAsync();
        var name = $"test_{Guid.NewGuid():N}";
        _databases.Add(name);
        await ExecuteAsync(adminConnectionString, $"CREATE DATABASE {name} TEMPLATE {Template}");
        var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = name,
            ConnectionIdleLifetime = 2,
            ConnectionPruningInterval = 1,
        }.ConnectionString;
        await using var context = NewContext(connectionString);
        await ReloadTypesAsync(context);
        return connectionString;
    }

    /// <summary>
    /// Creates the template and applies every migration to it once per process. Its connections are not pooled, so no session is
    /// left open on it when it is copied.
    /// </summary>
    private static async Task BuildTemplateAsync()
    {
        var adminConnectionString = await AdminConnectionStringAsync();
        await ExecuteAsync(adminConnectionString, $"CREATE DATABASE {Template}");
        var templateConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = Template,
            Pooling = false,
        }.ConnectionString;
        await using (var context = NewContext(templateConnectionString))
        {
            await context.Database.MigrateAsync();
        }

        Interlocked.Increment(ref _templateBuilds);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await batch.ExecuteNonQueryAsync();
    }

    /// <summary>Creates a new database migrated only up to the named target migration; later ones stay pending.</summary>
    public async Task<string> CreateDatabaseMigratedToAsync(string targetMigration)
    {
        var connectionString = await CreateEmptyDatabaseAsync();
        await using var context = NewContext(connectionString);
        await context.GetService<IMigrator>().MigrateAsync(targetMigration);
        await ReloadTypesAsync(context);
        return connectionString;
    }

    /// <summary>
    /// The context's data source cached the database's types when the empty database was created, before the
    /// migrations ran CREATE EXTENSION vector; without a reload, writing a Pgvector.Vector parameter fails
    /// with "datatype was not found in the current database info". In production the extension exists before
    /// the app first connects (the worker's migrate runs in its own process), so this is a test-container
    /// concern only. The reload goes through the context's own connection, so it reaches the data source EF
    /// caches for this connection string.
    /// </summary>
    private static async Task ReloadTypesAsync(OfferDbContext context)
    {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await connection.OpenAsync();
        await connection.ReloadTypesAsync();
        await connection.CloseAsync();
    }

    /// <summary>The container's stdout and stderr since the given time; Postgres writes its server log to stderr.</summary>
    public async Task<(string Stdout, string Stderr)> GetLogsAsync(DateTime since)
    {
        await _started.Value;
        // The container is shared by every class in the process, so the log holds their entries too.
        // Docker truncates until to whole seconds: a margin keeps an error logged in the current second included.
        return await _container.GetLogsAsync(since, DateTime.UtcNow.AddSeconds(5), timestampsEnabled: false);
    }

    /// <summary>A new DbContext on the given database, configured like the app's.</summary>
    public static OfferDbContext NewContext(string connectionString) =>
        new(new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql(connectionString).Options);

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// Drops this class's databases. The shared container outlives each class; the resource reaper removes it when the
    /// test process ends.
    /// </summary>
    public async Task DisposeAsync()
    {
        if (!_started.IsValueCreated || _databases.IsEmpty)
        {
            return;
        }

        var adminConnectionString = await GetConnectionStringAsync();
        while (_databases.TryTake(out var name))
        {
            // FORCE ends the sessions still in the class's idle pools.
            await ExecuteAsync(adminConnectionString, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        }
    }
}
