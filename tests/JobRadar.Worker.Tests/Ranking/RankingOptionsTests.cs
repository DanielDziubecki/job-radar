using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ranking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using JobRadar.Worker.Pipeline;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>Ranking:MaxAttempts in the worker host: validated on start, 2 by default; the job is registered and run only by the daily pipeline.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class RankingOptionsTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("6")]
    public async Task StartupFailsNamingTheSettingWhenMaxAttemptsIsOutsideOneToFive(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Ranking:MaxAttempts"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ranking:MaxAttempts", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxAttemptsIsTwoWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(2, host.Services.GetRequiredService<IOptions<RankingOptions>>().Value.MaxAttempts);
    }

    [Fact]
    public void TheWorkerHostRegistersTheRankingJob()
    {
        using var host = BuildHost([]);

        Assert.IsType<RankingJob>(host.Services.GetRequiredService<IRankingJob>());
    }

    [Fact]
    public void TheRankingJobIsRegisteredAndNoHostedServiceOtherThanThePipelineSchedulerRunsIt()
    {
        using var host = BuildHost([]);

        Assert.IsType<RankingJob>(host.Services.GetRequiredService<IRankingJob>());
        var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        Assert.Contains(typeof(PipelineHostedService), hosted);
        Assert.DoesNotContain(hosted, type => type.FullName?.Contains("Ranking", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
