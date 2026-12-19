using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Tests;

public sealed class SchemaReadinessHealthCheckTests
{
    private const string Secret = "Password=hunter2-unit-secret";
    private static readonly string[] Compiled = ["20260101000000_First", "20260102000000_Second"];

    [Fact]
    public void TheCompiledMigrationsAreTheOfferStorageMigrations()
    {
        Assert.Contains("20261210122738_InitialOfferStorage", SchemaReadinessHealthCheck.CompiledMigrationIds);
        Assert.Contains("20261217120000_AddDigestFeedback", SchemaReadinessHealthCheck.CompiledMigrationIds);
    }

    [Fact]
    public async Task ReportsHealthyWhenEveryCompiledMigrationIsApplied()
    {
        var factory = new FakeHistoryFactory(Compiled);
        var check = CreateCheck(factory, TimeSpan.FromSeconds(5), new CollectingLoggerProvider());

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task ReportsHealthyWhenTheDatabaseHasAppliedAMigrationThisBuildDoesNotKnow()
    {
        var factory = new FakeHistoryFactory([.. Compiled, "29991231000000_FutureMigration"]);
        var check = CreateCheck(factory, TimeSpan.FromSeconds(5), new CollectingLoggerProvider());

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task ReportsUnhealthyNamingNoMigrationWhenACompiledMigrationIsMissing()
    {
        var logs = new CollectingLoggerProvider();
        var check = CreateCheck(new FakeHistoryFactory([Compiled[0]]), TimeSpan.FromSeconds(5), logs);

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
        Assert.DoesNotContain("Second", result.Description ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("2026", result.Description ?? string.Empty, StringComparison.Ordinal);
        AssertNoLogContains(logs, "Second", "20260102000000", "First", "SELECT", "__EFMigrationsHistory");
    }

    [Fact]
    public async Task ReportsUnhealthyWithoutExceptionDetailsWhenConnectionOpenThrows()
    {
        var logs = new CollectingLoggerProvider();
        var marker = $"raw-msg-{Guid.NewGuid():N}";
        var check = CreateCheck(new ThrowingFactory(marker), TimeSpan.FromSeconds(5), logs);

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
        Assert.DoesNotContain("hunter2", result.Description ?? string.Empty, StringComparison.Ordinal);
        AssertNoLogContains(logs, "hunter2", marker, "   at ");
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsUnhealthyWithinTheTimeoutWhenConnectionOpenHangs(bool honourCancellation)
    {
        var check = CreateCheck(new HangingFactory(honourCancellation), TimeSpan.FromMilliseconds(200), new CollectingLoggerProvider());
        var stopwatch = Stopwatch.StartNew();

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
    }

    [Fact]
    public async Task CachesAHealthyResultAndQueriesNoMore()
    {
        var factory = new FakeHistoryFactory(Compiled);
        var check = CreateCheck(factory, TimeSpan.FromSeconds(5), new CollectingLoggerProvider());
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(NewContext(check))).Status);

        factory.Applied = [];
        var second = await check.CheckHealthAsync(NewContext(check));
        var third = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Healthy, second.Status);
        Assert.Equal(HealthStatus.Healthy, third.Status);
        Assert.Equal(1, factory.Opened);
    }

    [Fact]
    public async Task NeverCachesAnUnhealthyResult()
    {
        var factory = new FakeHistoryFactory([Compiled[0]]);
        var check = CreateCheck(factory, TimeSpan.FromSeconds(5), new CollectingLoggerProvider());
        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(NewContext(check))).Status);

        factory.Applied = Compiled;
        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(2, factory.Opened);
    }

    private static void AssertNoLogContains(CollectingLoggerProvider logs, params string[] forbidden) =>
        Assert.All(logs.Entries, entry =>
            Assert.All(entry.AllText(), text =>
                Assert.All(forbidden, f => Assert.DoesNotContain(f, text, StringComparison.Ordinal))));

    private static SchemaReadinessHealthCheck CreateCheck(IDbConnectionFactory factory, TimeSpan timeout, CollectingLoggerProvider logs)
    {
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        return new(
            factory,
            Options.Create(new DatabaseHealthCheckOptions { Timeout = timeout }),
            loggerFactory.CreateLogger<SchemaReadinessHealthCheck>(),
            Compiled);
    }

    private static HealthCheckContext NewContext(IHealthCheck check) => new()
    {
        Registration = new HealthCheckRegistration("schema", check, HealthStatus.Unhealthy, tags: null),
    };

    private sealed class ThrowingFactory(string marker) : IDbConnectionFactory
    {
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"cannot connect: {Secret} {marker}", new InvalidOperationException(Secret));
    }

    private sealed class HangingFactory(bool honourCancellation) : IDbConnectionFactory
    {
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), honourCancellation ? cancellationToken : CancellationToken.None);
            throw new InvalidOperationException("never opened");
        }
    }

    /// <summary>Opens fake connections whose every query returns <see cref="Applied"/> as a one-column result.</summary>
    private sealed class FakeHistoryFactory(IReadOnlyList<string> applied) : IDbConnectionFactory
    {
        private int _opened;

        public IReadOnlyList<string> Applied { get; set; } = applied;

        public int Opened => Volatile.Read(ref _opened);

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _opened);
            return Task.FromResult<DbConnection>(new HistoryConnection(Applied));
        }
    }

    private sealed class HistoryConnection(IReadOnlyList<string> applied) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "0";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close()
        {
        }

        public override void Open()
        {
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new HistoryCommand(applied);
    }

    private sealed class HistoryCommand(IReadOnlyList<string> applied) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery() => throw new NotSupportedException();

        public override object? ExecuteScalar() => throw new NotSupportedException();

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            var table = new DataTable();
            table.Columns.Add("MigrationId", typeof(string));
            foreach (var id in applied)
            {
                table.Rows.Add(id);
            }

            return table.CreateDataReader();
        }
    }
}
