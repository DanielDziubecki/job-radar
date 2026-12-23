using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests;

/// <summary>The API's shipped log levels: EF Core command lines stay out at Information, its warnings still log (#358).</summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class ApiLogLevelTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheShippedSettingsAnEfQueryLogsNoExecutedDbCommandLineWhileEfWarningsStillLog()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", database);
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated()));
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        });
        await using (factory)
        {
            using var scope = factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            Assert.Empty(await context.Offers.Where(o => o.Title == "no such offer").ToListAsync());

            var efCommand = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(DbLoggerCategory.Database.Command.Name);
            LogEfWarning(efCommand, "framework value");
        }

        Assert.DoesNotContain(logs.Entries, e => e.Category == DbLoggerCategory.Database.Command.Name && e.Level <= LogLevel.Information);
        Assert.Contains(logs.Entries, e => e.Category == DbLoggerCategory.Database.Command.Name
            && e.Level == LogLevel.Warning
            && e.Message.StartsWith("Synthetic EF warning", StringComparison.Ordinal));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Synthetic EF warning {Detail}")]
    private static partial void LogEfWarning(ILogger logger, string detail);
}
