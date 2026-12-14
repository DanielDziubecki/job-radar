using JobRadar.Api.Tests.Support;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests;

/// <summary>The telemetry configuration resolver and the shared registration, without any network call.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class TelemetryOptionsTests
{
    private readonly SyntheticLangfuseKeys _keys = SyntheticLangfuseKeys.Create("options");

    [Fact]
    public void BothKeysWithoutEndpointOverrideExportToTheLangfuseEuTracesUrl()
    {
        var options = new TelemetryOptions { Langfuse = { PublicKey = _keys.PublicValue, SecretKey = _keys.SecretValue } };

        var resolved = options.Resolve();

        Assert.True(resolved.LangfuseEnabled);
        Assert.Equal("https://cloud.langfuse.com/api/public/otel/v1/traces", resolved.LangfuseTracesEndpoint?.AbsoluteUri);
    }

    [Fact]
    public void BothKeysBindFromTheTelemetryConfigurationSection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:PublicKey"] = _keys.PublicValue,
            ["Telemetry:Langfuse:SecretKey"] = _keys.SecretValue,
            ["Telemetry:Otlp:Endpoint"] = "http://collector.internal:4318",
        }).Build();

        var resolved = TelemetryOptions.FromConfiguration(configuration).Resolve();

        Assert.Equal("https://cloud.langfuse.com/api/public/otel/v1/traces", resolved.LangfuseTracesEndpoint?.AbsoluteUri);
        Assert.Equal("http://collector.internal:4318/v1/metrics", resolved.OtlpMetricsEndpoint?.AbsoluteUri);
    }

    [Fact]
    public void HttpsNonLoopbackLangfuseEndpointIsEnabledWithItsTracesPath()
    {
        var options = new TelemetryOptions
        {
            Langfuse = { PublicKey = _keys.PublicValue, SecretKey = _keys.SecretValue, Endpoint = "https://langfuse.example.org/api/public/otel" },
        };

        var resolved = options.Resolve();

        Assert.True(resolved.LangfuseEnabled);
        Assert.Equal("https://langfuse.example.org/api/public/otel/v1/traces", resolved.LangfuseTracesEndpoint?.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://langfuse.example.org/api/public/otel@v2", "https://langfuse.example.org/api/public/otel@v2/v1/traces")]
    [InlineData("https://langfuse.example.org/@team/otel", "https://langfuse.example.org/@team/otel/v1/traces")]
    public void AnAtSignInTheEndpointPathIsNotTreatedAsCredentials(string endpoint, string expectedTracesUrl)
    {
        var options = new TelemetryOptions { Langfuse = { PublicKey = _keys.PublicValue, SecretKey = _keys.SecretValue, Endpoint = endpoint } };

        var resolved = options.Resolve();

        Assert.True(resolved.LangfuseEnabled);
        Assert.Equal(expectedTracesUrl, resolved.LangfuseTracesEndpoint?.AbsoluteUri);
    }

    [Theory]
    [InlineData("Telemetry:Langfuse:PublicKey")]
    [InlineData("Telemetry:Langfuse:SecretKey")]
    public async Task OneLangfuseKeyAloneDisablesLangfuseWithAnIncompleteWarningAndNoKey(string onlySetting)
    {
        var settings = new Dictionary<string, string?>
        {
            [onlySetting] = onlySetting.EndsWith("PublicKey", StringComparison.Ordinal) ? _keys.PublicValue : _keys.SecretValue,
        };

        var (resolved, logs) = await StartAndStopHostAsync(settings);

        Assert.False(resolved.LangfuseEnabled);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Langfuse configuration is incomplete", StringComparison.Ordinal));
        AssertNoLogContains(logs, _keys.PublicValue, _keys.SecretValue);
    }

    public static TheoryData<string, string, string[]> InvalidLangfuseEndpoints => new()
    {
        { "not a uri marker-relative", "malformed", ["marker-relative"] },
        { "api/public/otel-marker-relative", "malformed", ["otel-marker-relative"] },
        { "ftp://files.example.org/marker-ftp", "unsupported scheme", ["marker-ftp"] },
        { "http://langfuse.example.org/marker-plain-http", "HTTPS required for a non-loopback host", ["marker-plain-http"] },
        { "https://marker-user:marker-pass@langfuse.example.org/otel", "credentials not allowed", ["marker-user", "marker-pass"] },
        { "https://@langfuse.example.org/marker-empty-userinfo", "credentials not allowed", ["marker-empty-userinfo"] },
        { "https://langfuse.example.org/otel?marker-query=1", "query string not allowed", ["marker-query"] },
        { "https://langfuse.example.org/otel#marker-fragment", "fragment not allowed", ["marker-fragment"] },
    };

    [Theory]
    [MemberData(nameof(InvalidLangfuseEndpoints))]
    public async Task InvalidLangfuseEndpointDisablesLangfuseWithAWarningNamingSettingAndReasonButNotTheValue(
        string endpoint, string reason, string[] markers)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:PublicKey"] = _keys.PublicValue,
            ["Telemetry:Langfuse:SecretKey"] = _keys.SecretValue,
            ["Telemetry:Langfuse:Endpoint"] = endpoint,
        };

        var (resolved, logs) = await StartAndStopHostAsync(settings);

        Assert.False(resolved.LangfuseEnabled);
        Assert.Null(resolved.LangfuseTracesEndpoint);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("Telemetry:Langfuse:Endpoint", StringComparison.Ordinal)
            && e.Message.Contains(reason, StringComparison.Ordinal));
        AssertNoLogContains(logs, [endpoint, _keys.SecretValue, .. markers]);
    }

    public static TheoryData<string, string, string[]> InvalidOtlpEndpoints => new()
    {
        { "collector marker-relative", "malformed", ["marker-relative"] },
        { "/v1-marker-path-only", "malformed", ["v1-marker-path-only"] },
        { "grpc://collector.example.org:4317/marker-grpc", "unsupported scheme", ["marker-grpc"] },
        { "https://marker-user:marker-pass@collector.example.org:4318", "credentials not allowed", ["marker-user", "marker-pass"] },
        { "https://collector.example.org:4318?marker-query=1", "query string not allowed", ["marker-query"] },
        { "https://collector.example.org:4318#marker-fragment", "fragment not allowed", ["marker-fragment"] },
    };

    [Theory]
    [MemberData(nameof(InvalidOtlpEndpoints))]
    public async Task InvalidOtlpEndpointDisablesOtlpWithAWarningNamingSettingAndReasonButNotTheValue(
        string endpoint, string reason, string[] markers)
    {
        var settings = new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = endpoint };

        var (resolved, logs) = await StartAndStopHostAsync(settings);

        Assert.False(resolved.OtlpEnabled);
        Assert.Null(resolved.OtlpTracesEndpoint);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("Telemetry:Otlp:Endpoint", StringComparison.Ordinal)
            && e.Message.Contains(reason, StringComparison.Ordinal));
        AssertNoLogContains(logs, [endpoint, .. markers]);
    }

    [Fact]
    public void PlainHttpGenericOtlpEndpointOnANonLoopbackHostIsAllowed()
    {
        var options = new TelemetryOptions { Otlp = { Endpoint = "http://grafana-alloy:4318" } };

        var resolved = options.Resolve();

        Assert.True(resolved.OtlpEnabled);
        Assert.Equal("http://grafana-alloy:4318/v1/traces", resolved.OtlpTracesEndpoint?.AbsoluteUri);
        Assert.Equal("http://grafana-alloy:4318/v1/logs", resolved.OtlpLogsEndpoint?.AbsoluteUri);
    }

    /// <summary>Starts and stops a bare host with the shared telemetry registration; nothing is exported.</summary>
    private static async Task<(ResolvedTelemetry Resolved, CollectingLoggerProvider Logs)> StartAndStopHostAsync(
        Dictionary<string, string?> settings)
    {
        var logs = new CollectingLoggerProvider();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddJobRadarTelemetry("telemetry-options-tests");
        using var host = builder.Build();

        await host.StartAsync();
        await host.StopAsync();

        return (host.Services.GetRequiredService<ResolvedTelemetry>(), logs);
    }

    private static void AssertNoLogContains(CollectingLoggerProvider logs, params string[] forbidden) =>
        Assert.All(logs.Entries, entry => Assert.All(entry.AllText(), text =>
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal))));
}
