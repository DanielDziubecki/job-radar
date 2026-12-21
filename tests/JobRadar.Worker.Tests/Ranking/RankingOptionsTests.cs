using System.Globalization;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ranking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>Ranking:MaxAttempts in the worker host: validated on start, 2 by default; the job is registered (PipelineHostTests pins which hosted services run).</summary>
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

    // ---- M1-T12 AC1: the CV cap ------------------------------------------------------------------------------

    [Fact]
    public void MaxCvTokensIsFourThousandWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(4000, host.Services.GetRequiredService<IOptions<RankingOptions>>().Value.MaxCvTokens);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task StartupFailsNamingTheSettingWhenMaxCvTokensIsBelowOne(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Ranking:MaxCvTokens"] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ranking:MaxCvTokens", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACvOverTheCapIsCutAtTheLastWholeCharacterAndAMultiByteCharacterAtTheBoundaryIsNeverSplit()
    {
        // "abc" is 3 bytes, "ż" 2 bytes (bytes 4-5), "🚀" 4 bytes (bytes 6-9), "d" byte 10.
        const string cv = "abcż🚀d";

        Assert.Equal("abc", CvCap.Apply(cv, 4));
        Assert.Equal("abcż", CvCap.Apply(cv, 5));
        Assert.Equal("abcż", CvCap.Apply(cv, 8));
        Assert.Equal("abcż🚀", CvCap.Apply(cv, 9));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(4000)]
    public void ACvAtOrUnderTheCapIsSentUnchanged(int cap)
    {
        const string cv = "abcż🚀d";

        Assert.Equal(cv, CvCap.Apply(cv, cap));
    }

    // ---- M1-T3 AC8: the prefilter top-N ------------------------------------------------------------------------

    [Fact]
    public void PrefilterTopNIsZeroWhenTheSettingIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.Equal(0, host.Services.GetRequiredService<IOptions<RankingOptions>>().Value.PrefilterTopN);
    }

    [Fact]
    public async Task StartupFailsNamingTheSettingWhenPrefilterTopNIsNegative()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Ranking:PrefilterTopN"] = "-1" });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ranking:PrefilterTopN", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("5")]
    public async Task TheHostStartsWithPrefilterTopNZeroOrPositive(string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Ranking:PrefilterTopN"] = value });

        await host.StartAsync();

        Assert.Equal(int.Parse(value, CultureInfo.InvariantCulture), host.Services.GetRequiredService<IOptions<RankingOptions>>().Value.PrefilterTopN);
        await host.StopAsync();
    }

    // ---- M1-T4 AC7: the cascade switch ------------------------------------------------------------------------

    [Fact]
    public void TheCascadeIsOffWhenRankingCascadeEnabledIsAbsent()
    {
        using var host = BuildHost([]);

        Assert.False(host.Services.GetRequiredService<IOptions<RankingOptions>>().Value.Cascade.Enabled);
    }

    [Fact]
    public void TheCascadeIsOnWhenRankingCascadeEnabledIsTrue()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Ranking:Cascade:Enabled"] = "true" });

        Assert.True(host.Services.GetRequiredService<IOptions<RankingOptions>>().Value.Cascade.Enabled);
    }

    [Fact]
    public void TheWorkerHostRegistersTheRankingJob()
    {
        using var host = BuildHost([]);

        Assert.IsType<RankingJob>(host.Services.GetRequiredService<IRankingJob>());
    }

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
