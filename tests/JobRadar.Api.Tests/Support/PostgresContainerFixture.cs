using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Testcontainers.PostgreSql;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// One pgvector Postgres container shared by a test class. It starts on first use, so tests in
/// the class that don't need it (the fast loop) run without Docker.
/// </summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    // max_connections=300: with the pgvector plugin each options build can get its own connection pool, and
    // the parallel test classes together exhaust the server's default 100 ("too many clients already").
    // Test containers only; approved for #115 (Daniel's /pick 1).
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(PostgresImage.Name)
        .WithCommand("-c", "max_connections=300")
        .Build();
    // The database CreateMigratedDatabaseAsync copies. Tests never open it: Postgres refuses to copy a database
    // that has other sessions.
    private const string Template = "template_migrated";
    private readonly Lazy<Task> _started;
    private readonly Lazy<Task> _template;
    private int _templateBuilds;

    public PostgresContainerFixture()
    {
        _started = new Lazy<Task>(() => _container.StartAsync());
        _template = new Lazy<Task>(BuildTemplateAsync);
    }

    /// <summary>How many times the template was created and migrated; at most once per container.</summary>
    internal int TemplateBuilds => Volatile.Read(ref _templateBuilds);

    public async Task<string> GetConnectionStringAsync()
    {
        await _started.Value;
        return _container.GetConnectionString();
    }

    /// <summary>Creates a new, empty database in the container and returns its connection string.</summary>
    public async Task<string> CreateEmptyDatabaseAsync()
    {
        var adminConnectionString = await GetConnectionStringAsync();
        var name = $"test_{Guid.NewGuid():N}";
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
        await _template.Value;
        var adminConnectionString = await GetConnectionStringAsync();
        var name = $"test_{Guid.NewGuid():N}";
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
    /// Creates the template and applies every migration to it once. Its connections are not pooled, so no session is
    /// left open on it when it is copied.
    /// </summary>
    private async Task BuildTemplateAsync()
    {
        var adminConnectionString = await GetConnectionStringAsync();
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
        // Docker truncates until to whole seconds: a margin keeps an error logged in the current second included.
        return await _container.GetLogsAsync(since, DateTime.UtcNow.AddSeconds(5), timestampsEnabled: false);
    }

    /// <summary>A new DbContext on the given database, configured like the app's.</summary>
    public static OfferDbContext NewContext(string connectionString) =>
        new(new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql(connectionString).Options);

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}
