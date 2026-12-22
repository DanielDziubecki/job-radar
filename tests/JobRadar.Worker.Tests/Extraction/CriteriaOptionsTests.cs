using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Extraction;

/// <summary>Criteria:DropProbability in the worker host: validated on start, 0.9 by default.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class CriteriaOptionsTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("1.5")]
    public async Task StartupFailsNamingTheSettingWhenDropProbabilityIsOutsideZeroToOne(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Criteria:DropProbability"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Criteria:DropProbability", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DropProbabilityIsPointNineWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(0.9, host.Services.GetRequiredService<IOptions<CriteriaOptions>>().Value.DropProbability);
    }

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
