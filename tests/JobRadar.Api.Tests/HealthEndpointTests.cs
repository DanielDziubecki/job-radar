using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Api.Tests;

[Collection(HostTestsGroup.Name)]
public sealed class HealthEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly TimeSpan MaxResponseTime = TimeSpan.FromSeconds(10);
    private static readonly Uri HealthUri = new("/health", UriKind.Relative);

    private const string AllHealthy = """{"status":"Healthy","checks":{"database":"Healthy","schema":"Healthy"}}""";
    private const string SchemaPending = """{"status":"Unhealthy","checks":{"database":"Healthy","schema":"Unhealthy"}}""";
    private const string AllUnhealthy = """{"status":"Unhealthy","checks":{"database":"Unhealthy","schema":"Unhealthy"}}""";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthReturns200WhenDatabaseReachable()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(db, logs);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(AllHealthy, body);
        HealthAssertions.AssertExactBody(body, "Healthy");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthReturns503WhenSchemaNotMigrated()
    {
        var db = await postgres.CreateEmptyDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(db, logs);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(SchemaPending, body);
        HealthAssertions.AssertExactBody(body, "Unhealthy", database: "Healthy", schema: "Unhealthy");
        AssertNoProbeLeaks(logs, ContainerForbidden(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthReturns503WhenLatestMigrationPending()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddDigests");
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(db, logs);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(SchemaPending, body);
        Assert.All(MigrationTexts(), text => Assert.DoesNotContain(text, body, StringComparison.Ordinal));
        Assert.All(["digest_feedback", "__EFMigrationsHistory", "Exception", "Npgsql", "   at "], text =>
            Assert.DoesNotContain(text, body, StringComparison.Ordinal));
        AssertNoProbeLeaks(logs, ContainerForbidden(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthTurns200WithoutRestartOnceThePendingMigrationIsApplied()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddDigests");
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(db, logs);
        using var client = factory.CreateClient();
        using (var before = await client.GetAsync(HealthUri))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
            Assert.Equal(SchemaPending, await before.Content.ReadAsStringAsync());
        }

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await context.Database.MigrateAsync();
        }

        using var after = await client.GetAsync(HealthUri);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(AllHealthy, await after.Content.ReadAsStringAsync());
        AssertNoProbeLeaks(logs, ContainerForbidden(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthStaysHealthyOnANewerSchema()
    {
        const string futureMigration = "29991231000000_FutureMigration";
        var db = await postgres.CreateMigratedDatabaseAsync();
        await InsertHistoryRowAsync(db, futureMigration);
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(db, logs);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(AllHealthy, await response.Content.ReadAsStringAsync());
        AssertNoProbeLeaks(logs, [.. ContainerForbidden(db), futureMigration, "FutureMigration"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SchemaReadinessIsCachedWhileTheDatabaseProbeKeepsRunning()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        CountingConnectionFactory? counter = null;
        await using var factory = CreateFactory(db, logs).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDbConnectionFactory>();
                services.AddSingleton<IDbConnectionFactory>(provider =>
                    counter = new CountingConnectionFactory(ActivatorUtilities.CreateInstance<NpgsqlConnectionFactory>(provider)));
            }));
        using var client = factory.CreateClient();
        using (var first = await client.GetAsync(HealthUri))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        await DeleteHistoryRowAsync(db, "20261217120000_AddDigestFeedback");
        Assert.NotNull(counter);
        for (var i = 0; i < 2; i++)
        {
            var opened = counter.Opened;
            using var response = await client.GetAsync(HealthUri);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(AllHealthy, await response.Content.ReadAsStringAsync());
            Assert.Equal(opened + 1, counter.Opened);
        }

        AssertNoProbeLeaks(logs, ContainerForbidden(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthReturns503WhenDatabasePortClosed()
    {
        var port = FreeLocalPort();
        var password = $"fake-{Guid.NewGuid():N}";
        var connectionString = $"Host=127.0.0.1;Port={port};Username=jobradar;Password={password};Database=jobradar";

        await AssertUnhealthyWithoutLeaks(connectionString, password, port);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthReturns503Within10sWhenDatabaseStalls()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var held = new List<TcpClient>();
        using var stop = new CancellationTokenSource();
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await listener.AcceptTcpClientAsync(stop.Token));
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
        var password = $"fake-{Guid.NewGuid():N}";
        var connectionString = $"Host=127.0.0.1;Port={port};Username=jobradar;Password={password};Database=jobradar";

        try
        {
            await AssertUnhealthyWithoutLeaks(connectionString, password, port);
        }
        finally
        {
            await stop.CancelAsync();
            await acceptLoop;
            held.ForEach(c => c.Dispose());
            listener.Stop();
        }
    }

    [Fact]
    public async Task HealthLogsContainNoCredentialWhenDatabaseCheckThrows()
    {
        var credential = Guid.NewGuid().ToString("N");
        var marker = $"raw-msg-{Guid.NewGuid():N}";
        var port = FreeLocalPort();
        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var password = $"fake-{Guid.NewGuid():N}";
        var connectionString = $"Host=127.0.0.1;Port={portText};Username=jobradar;Password={password};Database=jobradar";
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(connectionString, logs).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDbConnectionFactory>();
                services.AddSingleton<IDbConnectionFactory>(new ThrowingConnectionFactory(credential, marker));
            }));
        using var client = factory.CreateClient();
        client.Timeout = MaxResponseTime;
        var stopwatch = Stopwatch.StartNew();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < MaxResponseTime, $"/health took {stopwatch.Elapsed}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(AllUnhealthy, body);
        Assert.All([connectionString, password, credential, marker, "127.0.0.1", portText, "Exception", "Npgsql", "Timeout", "   at "],
            text => Assert.DoesNotContain(text, body, StringComparison.Ordinal));
        var entries = logs.Entries;
        Assert.Contains(entries, e => e.Category.StartsWith("Microsoft.Extensions.Diagnostics.HealthChecks", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        AssertNoProbeLeaks(logs,
            [credential, marker, "Host=db", connectionString, password, "127.0.0.1", $":{portText}", $"Port={portText}"]);
    }

    private static async Task AssertUnhealthyWithoutLeaks(string connectionString, string password, int port)
    {
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(connectionString, logs);
        using var client = factory.CreateClient();
        client.Timeout = MaxResponseTime;
        var stopwatch = Stopwatch.StartNew();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < MaxResponseTime, $"/health took {stopwatch.Elapsed}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(AllUnhealthy, body);
        HealthAssertions.AssertExactBody(body, "Unhealthy");
        string[] forbidden =
        [
            connectionString, password, "127.0.0.1", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "Exception", "Npgsql", "Timeout", "   at ",
        ];
        Assert.All(forbidden, text => Assert.DoesNotContain(text, body, StringComparison.Ordinal));
        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        AssertNoProbeLeaks(logs, [connectionString, password, "127.0.0.1", $":{portText}", $"Port={portText}"]);
    }

    /// <summary>
    /// AC8: no log entry carries connection details, a migration id or name, the history or a table name, SQL or a
    /// stack trace. Warnings that name only an exception type stay allowed.
    /// </summary>
    private static void AssertNoProbeLeaks(CollectingLoggerProvider logs, IEnumerable<string> forbidden)
    {
        string[] always = [.. MigrationTexts(), "__EFMigrationsHistory", "digest_feedback", "SELECT", "   at "];
        string[] all = [.. forbidden, .. always];
        Assert.All(logs.Entries, entry => Assert.All(entry.AllText(), text =>
            Assert.All(all, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal))));
    }

    /// <summary>The fixture database's connection details: connection string, password, database name and mapped port.</summary>
    private static string[] ContainerForbidden(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var port = builder.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return [connectionString, builder.Password ?? string.Empty, builder.Database ?? string.Empty, $":{port}", $"Port={port}"];
    }

    /// <summary>Every compiled migration's id and name, e.g. 20261217120000_AddDigestFeedback and AddDigestFeedback.</summary>
    private static IEnumerable<string> MigrationTexts() =>
        SchemaReadinessHealthCheck.CompiledMigrationIds.SelectMany(id => new[] { id, id[(id.IndexOf('_', StringComparison.Ordinal) + 1)..] });

    private static async Task InsertHistoryRowAsync(string connectionString, string migrationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES (@id, '99.0.0')", connection);
        command.Parameters.AddWithValue("id", migrationId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteHistoryRowAsync(string connectionString, string migrationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id", connection);
        command.Parameters.AddWithValue("id", migrationId);
        await command.ExecuteNonQueryAsync();
    }

    private static WebApplicationFactory<Program> CreateFactory(string connectionString, CollectingLoggerProvider logs) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated()));
            builder.ConfigureLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        });

    private static int FreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Counts the connections the health checks open through <see cref="IDbConnectionFactory"/>.</summary>
    private sealed class CountingConnectionFactory(IDbConnectionFactory inner) : IDbConnectionFactory
    {
        private int _opened;

        public int Opened => Volatile.Read(ref _opened);

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _opened);
            return inner.OpenConnectionAsync(cancellationToken);
        }
    }

    private sealed class ThrowingConnectionFactory(string credential, string marker) : IDbConnectionFactory
    {
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                $"Failed to connect ({marker}): Host=db;Password={credential};",
                new InvalidOperationException(credential));
    }
}
