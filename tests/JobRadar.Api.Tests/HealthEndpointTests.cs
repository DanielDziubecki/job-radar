using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests;

[Collection(ApiHosts.Name)]
public sealed class HealthEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly TimeSpan MaxResponseTime = TimeSpan.FromSeconds(10);
    private static readonly Uri HealthUri = new("/health", UriKind.Relative);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HealthReturns200WhenDatabaseReachable()
    {
        await using var factory = CreateFactory(await postgres.GetConnectionStringAsync(), new CollectingLoggerProvider());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        HealthAssertions.AssertExactBody(body, "Healthy");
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
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory("Host=127.0.0.1;Port=1", logs).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDbConnectionFactory>();
                services.AddSingleton<IDbConnectionFactory>(new ThrowingConnectionFactory(credential));
            }));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"status":"Unhealthy","checks":{"database":"Unhealthy"}}""", body);
        var entries = logs.Entries;
        Assert.Contains(entries, e => e.Category.StartsWith("Microsoft.Extensions.Diagnostics.HealthChecks", StringComparison.Ordinal));
        Assert.All(entries, entry =>
            Assert.All(entry.AllText(), text => Assert.DoesNotContain(credential, text, StringComparison.Ordinal)));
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
        HealthAssertions.AssertExactBody(body, "Unhealthy");
        string[] forbidden =
        [
            connectionString, password, "127.0.0.1", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "Exception", "Npgsql", "Timeout", "   at ",
        ];
        Assert.All(forbidden, text => Assert.DoesNotContain(text, body, StringComparison.Ordinal));
        Assert.All(logs.Entries, entry =>
            Assert.All(entry.AllText(), text => Assert.DoesNotContain(password, text, StringComparison.Ordinal)));
    }

    private static WebApplicationFactory<Program> CreateFactory(string connectionString, CollectingLoggerProvider logs) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            // No exporter from live telemetry settings: these tests must not send signals anywhere.
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(TelemetryIsolation.Settings()));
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

    private sealed class ThrowingConnectionFactory(string credential) : IDbConnectionFactory
    {
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                $"Failed to connect: Host=db;Password={credential};",
                new InvalidOperationException(credential));
    }
}
