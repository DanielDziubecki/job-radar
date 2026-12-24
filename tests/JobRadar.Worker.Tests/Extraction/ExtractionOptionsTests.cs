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

    [Theory]
    [InlineData("0")]
    [InlineData("21")]
    public async Task StartupFailsNamingTheSettingAndItsRangeWhenMaxParallelIsOutsideOneToTwenty(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxParallel"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Extraction:MaxParallel", error.Message, StringComparison.Ordinal);
        Assert.Contains("from 1 to 20", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupFailsNamingTheSettingWhenMaxParallelIsNotANumber()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxParallel"] = "many" });

        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Extraction:MaxParallel", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupNamesBothSettingsWhenMaxAttemptsAndMaxParallelAreBothInvalid()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxAttempts"] = "0", ["Extraction:MaxParallel"] = "0" });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Extraction:MaxAttempts", error.Message, StringComparison.Ordinal);
        Assert.Contains("Extraction:MaxParallel", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxParallelIsFiveWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(5, host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.MaxParallel);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("6")]
    public async Task StartupFailsNamingTheSettingWhenMaxEmptyAnswerRetriesIsOutsideZeroToFive(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxEmptyAnswerRetries"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Extraction:MaxEmptyAnswerRetries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxEmptyAnswerRetriesIsOneWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(1, host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.MaxEmptyAnswerRetries);
    }

    [Fact]
    public void StopAfterConsecutiveFailuresIsTenWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(10, host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.StopAfterConsecutiveFailures);
    }

    [Fact]
    public void MaxUsdPerRunIsTwoDollarsWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(2.00m, host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.MaxUsdPerRun);
    }

    [Fact]
    public void MaxUsdPerRunCanBeRaisedBySetting()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxUsdPerRun"] = "5.50" });

        Assert.Equal(5.50m, host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.MaxUsdPerRun);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1001")]
    public async Task StartupFailsNamingTheSettingWhenStopAfterConsecutiveFailuresIsOutsideOneToOneThousand(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:StopAfterConsecutiveFailures"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Extraction:StopAfterConsecutiveFailures", error.Message, StringComparison.Ordinal);
        Assert.Contains("from 1 to 1000", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("")]
    [InlineData("abc")]
    public async Task StartupFailsNamingTheSettingWhenMaxUsdPerRunIsNotADecimalAboveZero(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Extraction:MaxUsdPerRun"] = value });

        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Extraction:MaxUsdPerRun", error.Message, StringComparison.Ordinal);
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
