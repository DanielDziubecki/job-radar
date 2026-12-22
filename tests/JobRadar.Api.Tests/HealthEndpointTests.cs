using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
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
        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("Npgsql", StringComparison.Ordinal));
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
        // #65 AC15: every migration except AddDigestItemSnapshots is applied.
        var db = await postgres.CreateDatabaseMigratedToAsync("AddOwnerProfile");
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
    public async Task HealthTurns200WithoutRestartOnceAddPgvectorStorageIsApplied()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddOfferSearchIndexes");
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
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthTurns200WithoutRestartOnceTheNewestMigrationIsApplied()
    {
        // Only this build's newest migration is pending; applying it turns /health from 503 to 200 on the same running host.
        string previous, newest;
        await using (var build = PostgresContainerFixture.NewContext("Host=localhost;Database=unused"))
        {
            var migrations = build.Database.GetMigrations().ToList();
            (previous, newest) = (migrations[^2], migrations[^1]);
        }

        var db = await postgres.CreateDatabaseMigratedToAsync(previous);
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
            await context.GetService<IMigrator>().MigrateAsync(newest);
        }

        using var after = await client.GetAsync(HealthUri);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(AllHealthy, await after.Content.ReadAsStringAsync());
        AssertNoProbeLeaks(logs, ContainerForbidden(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthStays503WhileAMigrationIsInFlightAndTurns200WhenItCommits()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddDigests");
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(db, logs);
        using var client = factory.CreateClient();
        client.Timeout = MaxResponseTime;

        // Unpooled, so disposing the holder ends its session and with it the lock, even if the rollback failed.
        var holder = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db) { Pooling = false }.ConnectionString);
        using var migrationCancel = new CancellationTokenSource();
        var migrationContext = new OfferDbContext(new DbContextOptionsBuilder<OfferDbContext>()
            .UseNpgsql(db, npgsql => npgsql.CommandTimeout((int)MigrationCommandTimeout.TotalSeconds)).Options);
        NpgsqlTransaction? holderTransaction = null;
        Task? migration = null;
        var passed = false;
        try
        {
            using (var setup = new CancellationTokenSource(BlockedDeadline))
            {
                await holder.OpenAsync(setup.Token);
                holderTransaction = await holder.BeginTransactionAsync(setup.Token);
                await using var lockCommand = new NpgsqlCommand("LOCK TABLE digest_items IN ACCESS EXCLUSIVE MODE", holder, holderTransaction);
                await lockCommand.ExecuteNonQueryAsync(setup.Token);
            }

            passed = await RunWhileLockedAsync();
        }
        finally
        {
            await ReleaseAndAwaitMigrationAsync(holder, holderTransaction, migrationCancel, migrationContext, migration, passed);
        }

        using var after = await client.GetAsync(HealthUri);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(AllHealthy, await after.Content.ReadAsStringAsync());
        Assert.True(await HistoryHasRowAsync(db, "20261217120000_AddDigestFeedback"),
            "Step 7: __EFMigrationsHistory has no row for the committed migration");
        AssertNoProbeLeaks(logs, ContainerForbidden(db));

        async Task<bool> RunWhileLockedAsync()
        {
            var holderPid = holder.ProcessID;
            migration = migrationContext.Database.MigrateAsync(migrationCancel.Token);
            await WaitUntilBlockedByAsync(db, holderPid, migration);

            var stopwatch = Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync(HealthUri);
            }
            catch (TaskCanceledException)
            {
                Assert.Fail($"Step 5: /health did not answer within {MaxResponseTime} while the migration was in flight");
                throw;
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();
                stopwatch.Stop();

                Assert.True(stopwatch.Elapsed < MaxResponseTime, $"Step 5: /health took {stopwatch.Elapsed}");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Equal(SchemaPending, body);
                Assert.False(migration.IsCompleted, "Step 5: the migration completed while the lock was still held");
            }

            return true;
        }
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

    private static readonly TimeSpan BlockedDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RollbackDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MigrationDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CancellationGrace = TimeSpan.FromSeconds(5);

    /// <summary>Above every bound the test waits for, so Npgsql's own command timeout never decides the outcome.</summary>
    private static readonly TimeSpan MigrationCommandTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Polls pg_stat_activity until a session on the test database is blocked by the holder. Every call, opening the
    /// connection included, runs under the 10 s deadline; fails with a named step if the deadline passes or the
    /// migration completes first.
    /// </summary>
    private static async Task WaitUntilBlockedByAsync(string connectionString, int holderPid, Task migration)
    {
        using var deadline = new CancellationTokenSource(BlockedDeadline);
        try
        {
            await using var observer = new NpgsqlConnection(connectionString);
            await observer.OpenAsync(deadline.Token);
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND @holder = ANY(pg_blocking_pids(pid))",
                observer);
            command.Parameters.AddWithValue("holder", holderPid);
            while (true)
            {
                Assert.False(migration.IsCompleted, "Step 4: the migration completed before it was seen blocked by the lock");
                var blocked = (long)(await command.ExecuteScalarAsync(deadline.Token) ?? 0L);
                if (blocked > 0)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Assert.Fail($"Step 4: the migration was not blocked by the holder within {BlockedDeadline}");
        }
    }

    /// <summary>
    /// Cleanup in order, every step bounded: roll the holder back (5 s) and dispose it regardless (5 s); cancel the
    /// migration on a failure path; await it (30 s), cancelling it if that runs out and giving it 5 s to stop; observe
    /// its outcome, then dispose its context. On a failure path cleanup errors are swallowed so the original failure
    /// surfaces; on the success path the first cleanup error fails the test with a named step.
    /// </summary>
    private static async Task ReleaseAndAwaitMigrationAsync(
        NpgsqlConnection holder,
        NpgsqlTransaction? holderTransaction,
        CancellationTokenSource migrationCancel,
        OfferDbContext migrationContext,
        Task? migration,
        bool passed)
    {
        var errors = new List<string>();
        try
        {
            using var rollback = new CancellationTokenSource(RollbackDeadline);
            if (holderTransaction is not null)
            {
                await holderTransaction.RollbackAsync(rollback.Token).WaitAsync(RollbackDeadline);
            }
        }
        catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            errors.Add($"Step 6: rolling back the holder failed ({exception.GetType().Name})");
        }

        try
        {
            await holder.DisposeAsync().AsTask().WaitAsync(RollbackDeadline);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            errors.Add($"Step 6: disposing the holder failed ({exception.GetType().Name})");
        }

        if (!passed)
        {
            await migrationCancel.CancelAsync();
        }

        if (migration is not null)
        {
            try
            {
                try
                {
                    await migration.WaitAsync(MigrationDeadline);
                }
                catch (TimeoutException)
                {
                    errors.Add($"Step 6: the migration did not finish within {MigrationDeadline} after the lock was released");
                    await migrationCancel.CancelAsync();
                    await migration.WaitAsync(CancellationGrace);
                }
            }
            catch (TimeoutException)
            {
                errors.Add($"Step 6: the migration did not stop within {CancellationGrace} after cancellation");
            }
            catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException or InvalidOperationException)
            {
                errors.Add($"Step 6: the migration failed ({exception.GetType().Name})");
            }
        }

        try
        {
            await migrationContext.DisposeAsync().AsTask().WaitAsync(CancellationGrace);
        }
        catch (TimeoutException)
        {
            errors.Add("Step 6: disposing the migration context timed out");
        }

        if (passed && errors.Count > 0)
        {
            Assert.Fail(string.Join("; ", errors));
        }
    }

    private static async Task<bool> HistoryHasRowAsync(string connectionString, string migrationId)
    {
        using var deadline = new CancellationTokenSource(MaxResponseTime);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id", connection);
        command.Parameters.AddWithValue("id", migrationId);
        return (long)(await command.ExecuteScalarAsync(deadline.Token) ?? 0L) == 1;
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
