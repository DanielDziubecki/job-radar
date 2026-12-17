using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using JobRadar.Worker.Pipeline;

namespace JobRadar.Worker.Tests.Digest;

/// <summary>The Digest settings in the worker host: validated on start, blank by default; the composer and sender are registered and run only by the pipeline.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class DigestOptionsTests
{
    // Synthetic signing material, built at run time from parts; never a real one.
    private static readonly string ValidSigner = string.Concat(Enumerable.Repeat("synthetic-digest-signing-", 2)) + "test";
    private const string ValidBaseUrl = "https://feedback.example.test/digest/feedback";

    [Theory]
    [InlineData("2")]
    [InlineData("11")]
    public async Task StartupFailsNamingTheSettingWhenMaxOffersIsOutsideThreeToTen(string value)
    {
        using var host = BuildHost(ValidSettings(maxOffers: value));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Digest:MaxOffers", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupFailsNamingTheSettingWhenANonBlankSigningKeyIsShorterThan32Bytes()
    {
        using var host = BuildHost(ValidSettings(signer: ValidSigner[..31]));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Digest:LinkSigningKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidSigner[..31], error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/digest/feedback")]
    [InlineData("feedback.example.test/digest")]
    [InlineData("ftp://feedback.example.test/digest")]
    [InlineData("https://feedback.example.test/digest?source=mail")]
    [InlineData("https://feedback.example.test/digest#vote")]
    [InlineData("https://feedback.example.test/digest/feedback ")]
    [InlineData(" https://feedback.example.test/digest/feedback")]
    [InlineData("https://feedback.example.test/digest/feedback\t")]
    public async Task StartupFailsNamingTheSettingWhenANonBlankFeedbackBaseUrlIsNotAnAbsoluteHttpUrlWithoutQueryOrFragment(string value)
    {
        using var host = BuildHost(ValidSettings(baseUrl: value));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Digest:FeedbackBaseUrl", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupSucceedsWithValidSyntheticDigestSettings()
    {
        using var host = BuildHost(ValidSettings());

        await host.StartAsync();
        await host.StopAsync();

        var options = host.Services.GetRequiredService<IOptions<DigestOptions>>().Value;
        Assert.Equal((5, ValidBaseUrl), (options.MaxOffers, options.FeedbackBaseUrl));
    }

    [Fact]
    public async Task StartupSucceedsWithTheShippedBlankKeyAndUrlAndMaxOffersIsTen()
    {
        using var host = BuildHost(ShippedDigestSettings());

        await host.StartAsync();
        await host.StopAsync();

        var options = host.Services.GetRequiredService<IOptions<DigestOptions>>().Value;
        Assert.Equal(10, options.MaxOffers);
        Assert.True(string.IsNullOrEmpty(options.LinkSigningKey));
        Assert.True(string.IsNullOrEmpty(options.FeedbackBaseUrl));
    }

    [Fact]
    public void TheShippedSettingsHaveMaxOffersTenAndABlankKeyAndUrl()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        Assert.Equal("10", configuration["Digest:MaxOffers"]);
        Assert.Equal(string.Empty, configuration["Digest:LinkSigningKey"]);
        Assert.Equal(string.Empty, configuration["Digest:FeedbackBaseUrl"]);
    }

    [Fact]
    public void TheWorkerHostRegistersTheDigestComposer()
    {
        using var host = BuildHost(ShippedDigestSettings());

        Assert.IsType<DigestComposer>(host.Services.GetRequiredService<IDigestComposer>());
    }

    [Fact]
    public void AddJobRadarDigestRegistersTheComposerAndAddJobRadarDigestFeedbackDoesNot()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(ValidSettings()).Build();
        var worker = new ServiceCollection().AddJobRadarDigest(configuration);
        var api = new ServiceCollection().AddJobRadarDigestFeedback(configuration);

        Assert.Contains(worker, d => d.ServiceType == typeof(IDigestComposer) && d.ImplementationType == typeof(DigestComposer));
        Assert.DoesNotContain(api, d => d.ServiceType == typeof(IDigestComposer));
        Assert.Contains(api, d => d.ServiceType == typeof(IDigestFeedbackRecorder));
    }

    [Fact]
    public void TheDigestComposerAndFileSenderAreRegisteredAndNoHostedServiceOtherThanThePipelineSchedulerRunsThem()
    {
        using var host = BuildHost(ShippedDigestSettings());

        Assert.IsType<FileDigestSender>(host.Services.GetRequiredService<IDigestSender>());
        var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        Assert.Contains(typeof(PipelineHostedService), hosted);
        Assert.DoesNotContain(hosted, type => type.FullName?.Contains("Digest", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>Valid synthetic Digest settings, with one value replaced.</summary>
    private static Dictionary<string, string?> ValidSettings(string maxOffers = "5", string? signer = null, string baseUrl = ValidBaseUrl) => new()
    {
        ["Digest:MaxOffers"] = maxOffers,
        ["Digest:LinkSigningKey"] = signer ?? ValidSigner,
        ["Digest:FeedbackBaseUrl"] = baseUrl,
    };

    /// <summary>
    /// The Digest section exactly as the shipped appsettings.json has it, layered last, so an ambient
    /// Digest__* environment variable or user secret on the machine cannot change the default case.
    /// </summary>
    private static Dictionary<string, string?> ShippedDigestSettings() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build()
            .GetSection("Digest")
            .AsEnumerable()
            .Where(p => p.Value is not null)
            .ToDictionary(p => p.Key, p => p.Value);

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
