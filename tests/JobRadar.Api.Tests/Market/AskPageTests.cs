using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Market;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Market;

/// <summary>
/// GET and POST /ask through the app's real routes against Postgres: owner sign-in, the antiforgery-protected
/// question form, the fake service's not-enough-data answer, answered rendering, refusals and content-free telemetry.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class AskPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    // ---- AC9: the default registration is the fake, and it answers NotEnoughData ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheDefaultRegistrationResolvesTheFakeServiceWhichAnswersNotEnoughDataWithNoSourcesOrTables()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);

        var service = factory.Services.GetRequiredService<IMarketQuestionService>();
        var answer = await service.AskAsync("Which companies hire .NET engineers for AI work on B2B in Warsaw?", CancellationToken.None);

        Assert.IsType<NotEnoughDataMarketQuestionService>(service);
        Assert.Equal(MarketAnswerStatus.NotEnoughData, answer.Status);
        Assert.False(string.IsNullOrWhiteSpace(answer.Text));
        Assert.Empty(answer.Citations);
        Assert.Empty(answer.SqlResults);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with substituted staging markers and the private-data flag, optionally
    /// replacing the question service and exporting to OTLP.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        IMarketQuestionService? service = null,
        OtlpTestReceiver? otlp = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Information));
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
                if (service is not null)
                {
                    services.AddSingleton(service);
                }
            });
        });
}
