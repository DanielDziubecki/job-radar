using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests;

/// <summary>
/// The worker's shipped log levels: EF Core and Npgsql command lines stay out of the console at Information, while
/// their warnings and errors still get through (#358).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class WorkerLogLevelTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Placeholder = "[omitted]";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheShippedSettingsDatabaseQueriesLogNoExecutedDbCommandOrNpgsqlLinesBelowWarning()
    {
        AssertTheTestOutputHoldsTheWorkerSettings();
        var database = await postgres.CreateMigratedDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        using var output = new CapturedConsole();
        using (var host = BuildHost(database, logs))
        {
            await host.StartAsync();
            using (var scope = host.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
                Assert.Empty(await context.Offers.Where(o => o.Title == "no such offer").ToListAsync());
            }

            var connections = host.Services.GetRequiredService<IDbConnectionFactory>();
            await using (var connection = await connections.OpenConnectionAsync(CancellationToken.None))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT count(*) FROM offers";
                Assert.Equal(0L, await command.ExecuteScalarAsync());
            }

            await host.StopAsync();
        }

        Assert.DoesNotContain(logs.Entries, e => e.Category == DbLoggerCategory.Database.Command.Name && e.Level <= LogLevel.Information);
        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("Npgsql", StringComparison.Ordinal) && e.Level < LogLevel.Warning);
        Assert.DoesNotContain("Executed DbCommand", output.StandardOutput + output.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheShippedSettingsEfAndNpgsqlWarningsAndErrorsStillReachTheProvidersAndTheConsole()
    {
        AssertTheTestOutputHoldsTheWorkerSettings();
        var database = await postgres.CreateMigratedDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        (string Category, LogLevel Level, string Template)[] entries =
        [
            (DbLoggerCategory.Database.Command.Name, LogLevel.Warning, "Synthetic EF warning {Detail}"),
            (DbLoggerCategory.Database.Command.Name, LogLevel.Error, "Synthetic EF error {Detail}"),
            ("Npgsql.Command", LogLevel.Warning, "Synthetic Npgsql warning {Detail}"),
        ];
        using var output = new CapturedConsole();
        using (var host = BuildHost(database, logs))
        {
            await host.StartAsync();
            var factory = host.Services.GetRequiredService<ILoggerFactory>();
            var efCommand = factory.CreateLogger(DbLoggerCategory.Database.Command.Name);
            LogEfWarning(efCommand, "framework value");
            LogEfError(efCommand, "framework value");
            LogNpgsqlWarning(factory.CreateLogger("Npgsql.Command"), "framework value");

            await host.StopAsync();
        }

        var console = output.StandardOutput + output.StandardError;
        foreach (var (category, level, template) in entries)
        {
            Assert.Contains(logs.Entries, e => e.Category == category && e.Level == level && e.Template == template);
            Assert.Contains(template.Replace("{Detail}", Placeholder, StringComparison.Ordinal), console, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("framework value", console, StringComparison.Ordinal);
    }

    /// <summary>The Worker.Tests output also references the API: its appsettings.json must not replace the worker's.</summary>
    private static void AssertTheTestOutputHoldsTheWorkerSettings()
    {
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();
        Assert.Equal("06:00:00", shipped["Pipeline:RunAt"]);
        Assert.Equal("00:01:00", shipped["Worker:HeartbeatInterval"]);
    }

    private static IHost BuildHost(string connectionString, CollectingLoggerProvider logs)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = connectionString,
        }));
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Synthetic EF warning {Detail}")]
    private static partial void LogEfWarning(ILogger logger, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Synthetic EF error {Detail}")]
    private static partial void LogEfError(ILogger logger, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Synthetic Npgsql warning {Detail}")]
    private static partial void LogNpgsqlWarning(ILogger logger, string detail);
}
