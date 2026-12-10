using System.Data.Common;
using System.Diagnostics;
using JobRadar.Core.Database;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Tests;

public sealed class DatabaseHealthCheckTests
{
    private const string Secret = "Password=hunter2-unit-secret";

    [Fact]
    public async Task ReportsUnhealthyWithoutExceptionDetailsWhenConnectionOpenThrows()
    {
        var check = CreateCheck(new ThrowingFactory(), TimeSpan.FromSeconds(5));

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
        Assert.DoesNotContain("hunter2", result.Description ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsUnhealthyWithinTheTimeoutWhenConnectionOpenHangsUntilCancelled()
    {
        var check = CreateCheck(new HangingFactory(honourCancellation: true), TimeSpan.FromMilliseconds(200));
        var stopwatch = Stopwatch.StartNew();

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
    }

    [Fact]
    public async Task ReportsUnhealthyWithinTheTimeoutEvenWhenConnectionOpenIgnoresCancellation()
    {
        var check = CreateCheck(new HangingFactory(honourCancellation: false), TimeSpan.FromMilliseconds(200));
        var stopwatch = Stopwatch.StartNew();

        var result = await check.CheckHealthAsync(NewContext(check));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
    }

    private static DatabaseHealthCheck CreateCheck(IDbConnectionFactory factory, TimeSpan timeout) =>
        new(factory, Options.Create(new DatabaseHealthCheckOptions { Timeout = timeout }), NullLogger<DatabaseHealthCheck>.Instance);

    private static HealthCheckContext NewContext(IHealthCheck check) => new()
    {
        Registration = new HealthCheckRegistration("database", check, HealthStatus.Unhealthy, tags: null),
    };

    private sealed class ThrowingFactory : IDbConnectionFactory
    {
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"cannot connect: {Secret}", new InvalidOperationException(Secret));
    }

    private sealed class HangingFactory(bool honourCancellation) : IDbConnectionFactory
    {
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), honourCancellation ? cancellationToken : CancellationToken.None);
            throw new InvalidOperationException("never opened");
        }
    }
}
