using JobRadar.Core.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>AC9 and AC10 of #163: configured sources are Fixture or Rss only and may not use the managed archive-key prefix.</summary>
public sealed class IngestionOptionsValidatorTests
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)";

    [Fact]
    public void AnEnabledExternalKindIsRejectedEvenWhenItsFactoryIsRegistered()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:board:Enabled"] = "true",
                ["Sources:board:Kind"] = "Recording",
            },
            new InMemoryRawOfferStore(),
            factories: new RecordingSourceFactory("Recording", _ => []));

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:Sources:board:Kind", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledSourceWithAnExplicitExternalKindIsRejectedEvenWhenItsFactoryIsRegistered()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:board:Enabled"] = "false",
                ["Sources:board:Kind"] = "Recording",
            },
            new InMemoryRawOfferStore(),
            factories: new RecordingSourceFactory("Recording", _ => []));

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:Sources:board:Kind", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("JustJoinIt", "true")]
    [InlineData("JustJoinIt", "false")]
    [InlineData("NoFluffJobs", "true")]
    [InlineData("NoFluffJobs", "false")]
    public void AConfiguredJustJoinItOrNoFluffJobsSourceIsRejectedListingOnlyFixtureOrRss(string kind, string enabled)
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:board:Enabled"] = enabled,
                ["Sources:board:Kind"] = kind,
            },
            new InMemoryRawOfferStore());

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:Sources:board:Kind must be 'Fixture' or 'Rss', even while disabled.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnabledFixtureSourceWithADirectoryPasses()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:fixture:Enabled"] = "true",
                ["Sources:fixture:Kind"] = "Fixture",
                ["Sources:fixture:Directory"] = AppContext.BaseDirectory,
            },
            new InMemoryRawOfferStore());

        var options = services.GetRequiredService<IOptions<IngestionOptions>>().Value;

        Assert.True(options.Sources["fixture"].Enabled);
    }

    [Fact]
    public void ADisabledSourceThatOmitsKindPasses()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:later:Enabled"] = "false",
            },
            new InMemoryRawOfferStore());

        var options = services.GetRequiredService<IOptions<IngestionOptions>>().Value;

        Assert.False(options.Sources["later"].Enabled);
    }

    [Fact]
    public void AnEnabledSourceNamedWithTheManagedPrefixInUpperCaseIsRejectedNamingTheSource()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:SRC-board:Enabled"] = "true",
                ["Sources:SRC-board:Kind"] = "Fixture",
                ["Sources:SRC-board:Directory"] = AppContext.BaseDirectory,
            },
            new InMemoryRawOfferStore());

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:Sources:SRC-board", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledSourceNamedWithTheManagedPrefixIsRejectedNamingTheSource()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:src-board:Enabled"] = "false",
            },
            new InMemoryRawOfferStore());

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:Sources:src-board", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void AMaxResponseBytesOfZeroOrLessIsRejectedNamingTheSetting(string value)
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Fetch:MaxResponseBytes"] = value,
            },
            new InMemoryRawOfferStore());

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:Fetch:MaxResponseBytes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APositiveMaxResponseBytesIsAccepted()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Fetch:MaxResponseBytes"] = "2048",
            },
            new InMemoryRawOfferStore());

        var options = services.GetRequiredService<IOptions<IngestionOptions>>().Value;

        Assert.Equal(2048, options.Fetch.MaxResponseBytes);
    }

    [Fact]
    public void AnUnsetMaxResponseBytesDefaultsTo32MiB()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?> { ["UserAgent"] = UserAgent },
            new InMemoryRawOfferStore());

        var options = services.GetRequiredService<IOptions<IngestionOptions>>().Value;

        Assert.Equal(33_554_432, options.Fetch.MaxResponseBytes);
    }
}
