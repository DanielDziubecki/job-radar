using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests;

/// <summary>OpenTelemetry in the API host: startup logs, in-memory spans and OTLP export to loopback receivers.</summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class TelemetryTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly Uri HealthUri = new("/health", UriKind.Relative);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutTelemetrySettingsTheApiStartsServesHealthAndLogsBothExportsDisabled()
    {
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), logs, new Dictionary<string, string?>());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        HealthAssertions.AssertExactBody(await response.Content.ReadAsStringAsync(), "Healthy");
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Langfuse export is disabled", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("OTLP export is disabled", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InMemorySpansCaptureExactlyOneServerSpanForAHealthRequest()
    {
        var spans = new InMemorySpans();
        await using var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), new CollectingLoggerProvider(), [], spans);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);

        var server = Assert.Single(spans.Spans, s => s.Activity.Kind == ActivityKind.Server);
        Assert.Equal("/health", server.Tag("http.route"));
        Assert.Equal("GET", server.Tag("http.request.method"));
        Assert.Equal("job-radar-api", server.ServiceName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseExportsTheHealthSpanWithBasicAuthAndNoSecretInLogs()
    {
        var keys = SyntheticLangfuseKeys.Create("api");
        await using var receiver = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), logs, LangfuseSettings(keys, $"{receiver.BaseUrl}/api/public/otel"), spans);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // The span has ended and waits in the export batch; no flush here, stopping the host must deliver it.
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
        }

        await receiver.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/api/public/otel/v1/traces")).Any(IsHealthServerSpan));
        var traces = receiver.On("/api/public/otel/v1/traces");
        Assert.NotEmpty(traces);
        Assert.All(traces, r => Assert.Equal("POST", r.Method));
        Assert.All(traces, r => Assert.Equal(keys.Authorization, r.Headers["Authorization"]));
        var span = Assert.Single(Otlp.Spans(traces), IsHealthServerSpan);
        Assert.Equal("job-radar-api", span.ServiceName);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information
            && e.Message == $"Langfuse export is enabled: http://127.0.0.1:{receiver.Port}/api/public/otel");
        AssertNoLogContains(logs, keys.SecretValue, keys.EncodedCredentials);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseAnswering503NeverBreaksRequestsOrShutdownAndLeaksNoSecret()
    {
        var keys = SyntheticLangfuseKeys.Create("api-503");
        await using var receiver = new OtlpTestReceiver(HttpStatusCode.ServiceUnavailable);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        // Disposed after the host, so it also sees what the exporter reports during shutdown.
        using var exporterDiagnostics = new OtlpExporterDiagnostics();
        var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), logs, LangfuseSettings(keys, receiver.BaseUrl), spans);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var first = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);

            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            Assert.True(
                await receiver.WaitUntilAsync(r => r.Any(x => x.Path == "/v1/traces"
                    && x.Answered == HttpStatusCode.ServiceUnavailable
                    && Otlp.Spans([x]).Any(IsHealthServerSpan))),
                "no export attempt answered with 503 was recorded");

            using var second = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        AssertNoLogContains(logs, keys.SecretValue, keys.EncodedCredentials, keys.Authorization);
        AssertNoExporterEventContains(exporterDiagnostics, keys.SecretValue, keys.EncodedCredentials, keys.Authorization);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseOnAClosedPortNeverBreaksRequestsOrShutdownAndLeaksNoSecret()
    {
        var keys = SyntheticLangfuseKeys.Create("api-closed");
        var closedPort = OtlpTestReceiver.FreeLoopbackPort();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        // Disposed after the host, so it also sees what the exporter reports during shutdown.
        using var exporterDiagnostics = new OtlpExporterDiagnostics();
        var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), logs, LangfuseSettings(keys, $"http://127.0.0.1:{closedPort}"), spans);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var first = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);

            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            // The exporter reports the refused connection to the closed port through its own diagnostics.
            Assert.Contains(exporterDiagnostics.Events, e => e.Name == "FailedToReachCollector"
                && e.Text.Contains($"127.0.0.1:{closedPort}/v1/traces", StringComparison.Ordinal));

            using var second = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        AssertNoLogContains(logs, keys.SecretValue, keys.EncodedCredentials, keys.Authorization);
        AssertNoExporterEventContains(exporterDiagnostics, keys.SecretValue, keys.EncodedCredentials, keys.Authorization);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlainHttpLangfuseNeverConnectsWhenItsLoopbackHostNameResolvesToANonLoopbackAddress()
    {
        var keys = SyntheticLangfuseKeys.Create("api-resolve-away");
        await using var receiver = new OtlpTestReceiver();
        var away = NonLoopbackAddress();
        using var offMachine = RecordingTcpProxy.TryListenOn(away, receiver.Port);
        var spans = new InMemorySpans();
        var logs = new CollectingLoggerProvider();
        using var exporterDiagnostics = new OtlpExporterDiagnostics();
        var resolver = new FixedHostResolver("localhost", away);
        var factory = CreateFactory(
            await postgres.CreateMigratedDatabaseAsync(), logs, LangfuseSettings(keys, $"http://localhost:{receiver.Port}"), spans, resolver);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
        }

        await Task.Delay(TimeSpan.FromSeconds(1)); // room for any late background export to show up
        Assert.True(resolver.Lookups > 0, "the exporter never asked the resolver where localhost points");
        Assert.Empty(receiver.Requests);
        Assert.Equal(0, offMachine?.Connections ?? 0);
        AssertNoLogContains(logs, keys.SecretValue, keys.EncodedCredentials, keys.Authorization);
        AssertNoExporterEventContains(exporterDiagnostics, keys.SecretValue, keys.EncodedCredentials, keys.Authorization);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlainHttpLangfuseOnALoopbackHostNameExportsOnlyToItsLoopbackAddress()
    {
        var keys = SyntheticLangfuseKeys.Create("api-resolve-loopback");
        await using var receiver = new OtlpTestReceiver();
        var away = NonLoopbackAddress();
        using var offMachine = RecordingTcpProxy.TryListenOn(away, receiver.Port);
        var spans = new InMemorySpans();
        // The non-loopback address comes first; it must be skipped, not tried. The system's own loopback addresses
        // follow in the system's order, the order the receiver used to bind its "localhost" prefix.
        var systemLoopback = (await Dns.GetHostAddressesAsync("localhost")).Where(IPAddress.IsLoopback);
        var resolver = new FixedHostResolver("localhost", [away, .. systemLoopback]);
        var factory = CreateFactory(
            await postgres.CreateMigratedDatabaseAsync(), new CollectingLoggerProvider(), LangfuseSettings(keys, $"http://localhost:{receiver.Port}"), spans, resolver);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
        }

        Assert.True(await receiver.WaitUntilAsync(r => Otlp.Spans(r).Any(IsHealthServerSpan)), "the health span never reached the loopback receiver");
        Assert.All(receiver.On("/v1/traces"), r => Assert.Equal(keys.Authorization, r.Headers["Authorization"]));
        Assert.Equal(0, offMachine?.Connections ?? 0);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseOnLoopbackIsReachedDirectlyEvenWhenAProxyIsConfigured()
    {
        var keys = SyntheticLangfuseKeys.Create("api-proxy");
        await using var receiver = new OtlpTestReceiver();
        using var proxy = new RecordingTcpProxy();
        var spans = new InMemorySpans();
        var previousProxy = HttpClient.DefaultProxy;
        // Only requests to the Langfuse receiver are sent to the proxy, so other traffic in the process is unaffected.
        HttpClient.DefaultProxy = new OnlyPortProxy(proxy.Address, receiver.Port);
        try
        {
            var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), new CollectingLoggerProvider(), LangfuseSettings(keys, receiver.BaseUrl), spans);
            await using (factory)
            {
                using var client = factory.CreateClient();
                using var response = await client.GetAsync(HealthUri);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
            }
        }
        finally
        {
            HttpClient.DefaultProxy = previousProxy;
        }

        await receiver.WaitUntilAsync(r => Otlp.Spans(r).Any(IsHealthServerSpan));
        Assert.Contains(receiver.On("/v1/traces"), r => r.Headers.GetValueOrDefault("Authorization") == keys.Authorization);
        Assert.Equal(0, proxy.Connections);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AmbientTelemetryEnvironmentVariablesDoNotReachATestHostWithoutTelemetrySettings()
    {
        await using var ambient = new OtlpTestReceiver();
        using var environment = new AmbientTelemetryEnvironment(SyntheticLangfuseKeys.Create("api-ambient"), ambient.BaseUrl);
        var logs = new CollectingLoggerProvider();
        var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), logs, []);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Langfuse export is disabled", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("OTLP export is disabled", StringComparison.Ordinal));
        Assert.Empty(ambient.Requests);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AmbientTelemetryEnvironmentVariablesDoNotAddAnExporterBesideTheOneATestConfigures()
    {
        await using var ambient = new OtlpTestReceiver();
        await using var receiver = new OtlpTestReceiver();
        using var environment = new AmbientTelemetryEnvironment(SyntheticLangfuseKeys.Create("api-ambient"), ambient.BaseUrl);
        var logs = new CollectingLoggerProvider();
        var factory = CreateFactory(
            await postgres.CreateMigratedDatabaseAsync(),
            logs,
            new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = receiver.BaseUrl });
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Langfuse export is disabled", StringComparison.Ordinal));
        Assert.NotEmpty(receiver.On("/v1/traces"));
        Assert.Empty(ambient.Requests);
    }

    public static TheoryData<string, string> RejectedEndpointForms => new()
    {
        { "userinfo", "Telemetry:Langfuse:Endpoint" },
        { "query", "Telemetry:Langfuse:Endpoint" },
        { "fragment", "Telemetry:Langfuse:Endpoint" },
        { "userinfo", "Telemetry:Otlp:Endpoint" },
        { "query", "Telemetry:Otlp:Endpoint" },
        { "fragment", "Telemetry:Otlp:Endpoint" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(RejectedEndpointForms))]
    public async Task RejectedEndpointNeverReceivesARequestAndItsMarkersNeverReachLogs(string form, string setting)
    {
        await using var receiver = new OtlpTestReceiver();
        var userMarker = $"user-{Guid.NewGuid():N}";
        var passwordMarker = $"pw-{Guid.NewGuid():N}";
        var queryMarker = $"query-{Guid.NewGuid():N}";
        var fragmentMarker = $"fragment-{Guid.NewGuid():N}";
        var endpoint = form switch
        {
            "userinfo" => $"http://{userMarker}:{passwordMarker}@127.0.0.1:{receiver.Port}",
            "query" => $"{receiver.BaseUrl}?{queryMarker}",
            _ => $"{receiver.BaseUrl}#{fragmentMarker}",
        };
        var settings = setting == "Telemetry:Langfuse:Endpoint"
            ? LangfuseSettings(SyntheticLangfuseKeys.Create("api-rejected"), endpoint)
            : new Dictionary<string, string?> { [setting] = endpoint };
        var logs = new CollectingLoggerProvider();
        var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), logs, settings);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        await Task.Delay(TimeSpan.FromSeconds(1)); // room for any late background export to show up
        Assert.Empty(receiver.Requests);
        AssertNoLogContains(logs, userMarker, passwordMarker, queryMarker, fragmentMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GenericOtlpExportsApiTracesMetricsAndLogs()
    {
        await using var receiver = new OtlpTestReceiver();
        var message = $"telemetry test message {Guid.NewGuid():N}";
        var spans = new InMemorySpans();
        var factory = CreateFactory(
            await postgres.CreateMigratedDatabaseAsync(),
            new CollectingLoggerProvider(),
            new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = receiver.BaseUrl },
            spans);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JobRadar.Api.Tests");
            LogTestMessage(logger, message);
            // The span has ended and waits in the export batch; no flush here, stopping the host must deliver everything.
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
        }

        await receiver.WaitUntilAsync(r =>
            Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(IsHealthServerSpan)
            && Otlp.Metrics(r.Where(x => x.Path == "/v1/metrics")).Any(m => m.Name == "http.server.request.duration")
            && Otlp.Logs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Attributes.Values.Contains(message)));
        var traces = receiver.On("/v1/traces");
        var metrics = receiver.On("/v1/metrics");
        var logRecords = receiver.On("/v1/logs");
        Assert.Contains(Otlp.Spans(traces), s => s.ServiceName == "job-radar-api" && IsHealthServerSpan(s));
        Assert.Contains(Otlp.Metrics(metrics), m => m.ServiceName == "job-radar-api" && m.Name == "http.server.request.duration");
        Assert.Contains(Otlp.Logs(logRecords), l => l.ServiceName == "job-radar-api" && l.Attributes.Values.Contains(message));
        Assert.All(receiver.Requests, r => Assert.Equal("POST", r.Method));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseGetsOnlyAuthenticatedTracesWhileTheGenericReceiverGetsEverySignalWithoutCredentials()
    {
        var keys = SyntheticLangfuseKeys.Create("api-both");
        await using var langfuse = new OtlpTestReceiver();
        await using var generic = new OtlpTestReceiver();
        var settings = LangfuseSettings(keys, langfuse.BaseUrl);
        settings["Telemetry:Otlp:Endpoint"] = generic.BaseUrl;
        var spans = new InMemorySpans();
        var factory = CreateFactory(await postgres.CreateMigratedDatabaseAsync(), new CollectingLoggerProvider(), settings, spans);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // The span has ended and waits in the export batches; no flush here, stopping the host must deliver it.
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
        }

        await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Any(IsHealthServerSpan));
        await generic.WaitUntilAsync(r =>
            Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(IsHealthServerSpan)
            && r.Any(x => x.Path == "/v1/metrics") && r.Any(x => x.Path == "/v1/logs"));
        Assert.Contains(Otlp.Spans(langfuse.Requests), IsHealthServerSpan);
        Assert.All(langfuse.Requests, r => Assert.Equal("/v1/traces", r.Path));
        Assert.All(langfuse.Requests, r => Assert.Equal(keys.Authorization, r.Headers["Authorization"]));
        Assert.NotEmpty(generic.On("/v1/traces"));
        Assert.NotEmpty(generic.On("/v1/metrics"));
        Assert.NotEmpty(generic.On("/v1/logs"));
        Assert.All(generic.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));
        Assert.All(generic.Requests, r =>
        {
            var everything = string.Join("\n", r.Headers.Select(h => $"{h.Key}: {h.Value}")) + Encoding.UTF8.GetString(r.Body);
            Assert.DoesNotContain(keys.PublicValue, everything, StringComparison.Ordinal);
            Assert.DoesNotContain(keys.SecretValue, everything, StringComparison.Ordinal);
            Assert.DoesNotContain(keys.EncodedCredentials, everything, StringComparison.Ordinal);
        });
    }

    private static bool IsHealthServerSpan(Otlp.Span span) =>
        span.Kind == Otlp.SpanKindServer && span.Attributes.GetValueOrDefault("http.route") == "/health";

    private static Dictionary<string, string?> LangfuseSettings(SyntheticLangfuseKeys keys, string endpoint) => new()
    {
        ["Telemetry:Langfuse:PublicKey"] = keys.PublicValue,
        ["Telemetry:Langfuse:SecretKey"] = keys.SecretValue,
        ["Telemetry:Langfuse:Endpoint"] = endpoint,
    };

    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        CollectingLoggerProvider logs,
        Dictionary<string, string?> settings,
        InMemorySpans? spans = null,
        TelemetryHostResolver? resolver = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            // The last configuration layer: every telemetry setting blank unless this test sets it.
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));

            builder.ConfigureLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            if (spans is not null)
            {
                builder.ConfigureTestServices(spans.AttachTo);
            }

            if (resolver is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton(resolver));
            }
        });

    /// <summary>Exports everything recorded so far, synchronously, before the host is stopped.</summary>
    private static void FlushTelemetry(IServiceProvider services)
    {
        services.GetRequiredService<TracerProvider>().ForceFlush();
        services.GetRequiredService<MeterProvider>().ForceFlush();
        services.GetRequiredService<LoggerProvider>().ForceFlush();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Message}")]
    private static partial void LogTestMessage(ILogger logger, string message);

    private static void AssertNoLogContains(CollectingLoggerProvider logs, params string[] forbidden) =>
        Assert.All(logs.Entries, entry => Assert.All(entry.AllText(), text =>
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal))));

    private static void AssertNoExporterEventContains(OtlpExporterDiagnostics diagnostics, params string[] forbidden) =>
        Assert.All(diagnostics.Events, e => Assert.All(forbidden, value =>
        {
            Assert.DoesNotContain(value, e.Name, StringComparison.Ordinal);
            Assert.DoesNotContain(value, e.Text, StringComparison.Ordinal);
        }));

    /// <summary>A non-loopback address of this machine, or a documentation address (TEST-NET-1) when it has none.</summary>
    private static IPAddress NonLoopbackAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
        ?? IPAddress.Parse("192.0.2.1");

    /// <summary>Answers one host name with fixed addresses (as a hijacked or misconfigured resolver would) and counts lookups.</summary>
    private sealed class FixedHostResolver(string host, params IPAddress[] addresses) : TelemetryHostResolver
    {
        private int _lookups;

        public int Lookups => Volatile.Read(ref _lookups);

        public override Task<IPAddress[]> ResolveAsync(string requested, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lookups);
            return string.Equals(requested, host, StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(addresses)
                : base.ResolveAsync(requested, cancellationToken);
        }
    }

    /// <summary>A proxy that sends only requests for one loopback port to <paramref name="proxy"/> and bypasses the rest.</summary>
    private sealed class OnlyPortProxy(Uri proxy, int port) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination) => proxy;

        public bool IsBypassed(Uri host) => host.Port != port;
    }

    /// <summary>A loopback TCP listener standing in for a proxy: it counts connections and closes them.</summary>
    private sealed class RecordingTcpProxy : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private int _connections;

        public RecordingTcpProxy()
            : this(IPAddress.Loopback, 0)
        {
        }

        private RecordingTcpProxy(IPAddress address, int port)
        {
            _listener = new TcpListener(address, port);
            _listener.Start();
            var bound = (IPEndPoint)_listener.LocalEndpoint;
            Address = new Uri($"http://{bound.Address}:{bound.Port}");
            _ = Task.Run(AcceptLoopAsync);
        }

        public Uri Address { get; }

        /// <summary>Listens on <paramref name="address"/>:<paramref name="port"/>, or returns null when this machine can't bind it.</summary>
        public static RecordingTcpProxy? TryListenOn(IPAddress address, int port)
        {
            try
            {
                return new RecordingTcpProxy(address, port);
            }
            catch (SocketException)
            {
                return null;
            }
        }

        public int Connections => Volatile.Read(ref _connections);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }
    }
}
