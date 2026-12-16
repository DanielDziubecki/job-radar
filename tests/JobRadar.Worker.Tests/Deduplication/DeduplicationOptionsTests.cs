using JobRadar.Api.Tests.Support;
using JobRadar.Core.Deduplication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Deduplication;

/// <summary>Deduplication:Similarity:{Threshold,WindowDays}: validated on start in the worker host, 0.92 and 30 by default.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class DeduplicationOptionsTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("abc")]
    public async Task StartupFailsNamingTheSettingWhenTheThresholdIsNotANumberAboveZeroAndAtMostOne(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { [DeduplicationOptions.ThresholdSetting] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Deduplication:Similarity:Threshold", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("366")]
    public async Task StartupFailsNamingTheSettingWhenWindowDaysIsOutsideOneTo365(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { [DeduplicationOptions.WindowDaysSetting] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Deduplication:Similarity:WindowDays", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheThresholdIs092AndWindowDaysIs30WhenNeitherKeyIsConfigured()
    {
        // Only in-memory sources, so nothing from the environment or appsettings can set the keys.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Unrelated:Key"] = "x" })
            .Build();
        var services = new ServiceCollection();
        services.AddJobRadarDeduplication(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<DeduplicationOptions>>().Value;

        Assert.Equal(0.92, options.Similarity.Threshold);
        Assert.Equal(30, options.Similarity.WindowDays);
    }

    [Fact]
    public void TheWorkerHostRegistersTheDeduplicationJob()
    {
        using var host = BuildHost([]);

        Assert.IsType<DeduplicationJob>(host.Services.GetRequiredService<IDeduplicationJob>());
    }

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
