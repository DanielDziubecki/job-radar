using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests.Ingestion;

[Collection(HostTestsGroup.Name)]
public sealed class IngestionHostTests
{
    public static TheoryData<string, string?, string> InvalidSettings => new()
    {
        { "Ingestion:UserAgent", null, "Ingestion:UserAgent" },
        { "Ingestion:UserAgent", "", "Ingestion:UserAgent" },
        { "Ingestion:Sources:fixture:Enabled", "true", "Ingestion:Sources:fixture:Directory" },
        { "Ingestion:Sources:src-board:Enabled", "false", "Ingestion:Sources:src-board" },
        { "Ingestion:Sources:fixture:Kind", "Recording", "Ingestion:Sources:fixture:Kind" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task StartupFailsNamingTheSettingAndTheJobNeverRunsWhenIngestionSettingsAreInvalid(string key, string? value, string expectedSetting)
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?> { [key] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(expectedSetting, error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task StartupFailsNamingTheDirectoryWhenAnEnabledFixtureSourceHasNoDirectorySetting()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:fixture:Enabled"] = "true",
            ["Ingestion:Sources:fixture:Directory"] = null,
        });
        Assert.Null(host.Services.GetRequiredService<IConfiguration>()["Ingestion:Sources:fixture:Directory"]);

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:fixture:Directory", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task StartupFailsNamingTheSourceWhenAnEnabledSourceNameIsLongerThanTheStorageLimit()
    {
        var name = new string('n', 101);
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            [$"Ingestion:Sources:{name}:Enabled"] = "true",
            [$"Ingestion:Sources:{name}:Kind"] = "Fixture",
            [$"Ingestion:Sources:{name}:Directory"] = AppContext.BaseDirectory,
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains($"Ingestion:Sources:{name}", error.Message, StringComparison.Ordinal);
        Assert.Contains("100", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task HostStartsWithAnEnabledSourceNameAtTheStorageLimit()
    {
        var name = new string('n', 100);
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            [$"Ingestion:Sources:{name}:Enabled"] = "true",
            [$"Ingestion:Sources:{name}:Kind"] = "Fixture",
            [$"Ingestion:Sources:{name}:Directory"] = AppContext.BaseDirectory,
        });

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task StartupFailsNamingTheSourceWhenAnEnabledFixtureSourceUsesTheManagedPrefix()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:SRC-board:Enabled"] = "true",
            ["Ingestion:Sources:SRC-board:Kind"] = "Fixture",
            ["Ingestion:Sources:SRC-board:Directory"] = AppContext.BaseDirectory,
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:SRC-board", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task StartupFailsNamingTheKindWhenAnEnabledSourceUsesAnExternalKind()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:board:Enabled"] = "true",
            ["Ingestion:Sources:board:Kind"] = "Recording",
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:board:Kind", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task HostStartsWithTheShippedSettingsAndTheFixtureSourceDisabled()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>());

        await host.StartAsync();
        await host.StopAsync();

        var options = host.Services.GetRequiredService<IOptions<IngestionOptions>>().Value;
        Assert.False(options.Sources["fixture"].Enabled);
        Assert.Empty(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
    }

    /// <summary>
    /// The real worker host over the shipped appsettings.json, with the given overrides (a null value removes
    /// the setting), a controllable clock and a recording job in place of the real one.
    /// </summary>
    private static IHost BuildHost(TimeProvider time, RecordingIngestionJob job, Dictionary<string, string?> overrides)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        foreach (var (key, value) in overrides.Where(p => p.Value is not null))
        {
            builder.Configuration[key] = value;
        }

        foreach (var (key, _) in overrides.Where(p => p.Value is null))
        {
            RemoveSetting(builder, key);
        }

        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated());
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton<IIngestionJob>(job);
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    private static void RemoveSetting(HostApplicationBuilder builder, string key)
    {
        // Configuration can't delete a key, so the shipped JSON source is rebuilt without it.
        var flattened = builder.Configuration.AsEnumerable()
            .Where(p => p.Value is not null && !string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var sources = builder.Configuration.Sources;
        sources.Clear();
        builder.Configuration.AddInMemoryCollection(flattened);
    }

    private sealed class RecordingIngestionJob : IIngestionJob
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            return Task.FromResult(new IngestionRunSummary([]));
        }
    }
}
