using JobRadar.Api.Tests.Support;
using JobRadar.Core.Extraction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Extraction;

/// <summary>Extraction:MaxAttempts in the worker host: validated on start, 2 by default.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class ExtractionOptionsTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("6")]
    public async Task StartupFailsNamingTheSettingWhenMaxAttemptsIsOutsideOneToFive(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxAttempts"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Extraction:MaxAttempts", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxAttemptsIsTwoWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(2, host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.MaxAttempts);
    }

    [Fact]
    public void TheWorkerHostRegistersTheExtractionJob()
    {
        using var host = BuildHost([]);

        Assert.IsType<ExtractionJob>(host.Services.GetRequiredService<IExtractionJob>());
    }

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
