using System.Net;
using System.Text;
using JobRadar.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests;

/// <summary>
/// Changes the process-wide default HTTP proxy, so it runs alone: no other test may send HTTP meanwhile.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideProxy
{
    public const string Name = "Process-wide HTTP proxy";
}

/// <summary>The cleartext loopback Langfuse exception never leaves the machine through a proxy.</summary>
[Collection(ProcessWideProxy.Name)]
public sealed class LangfuseLoopbackTransportTests
{
    private const string PublicKey = "pk-lf-synthetic-proxy-public-7a90";
    private const string SecretKey = "sk-lf-synthetic-proxy-secret-1d6f";
    private static readonly Uri HealthUri = new("/health", UriKind.Relative);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LoopbackLangfuseExportGoesDirectlyToTheEndpointEvenWhenAProcessProxyCoversLoopback()
    {
        await using var receiver = new OtlpTestReceiver();
        await using var proxy = new RecordingProxy();
        var originalProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy(proxy.Uri) { BypassProxyOnLocal = false };
        try
        {
            // Control: the proxy really applies to loopback for an ordinary HTTP client.
            using (var ordinary = new HttpClient())
            using (await ordinary.GetAsync(new Uri($"{receiver.BaseUrl}/control")))
            {
            }

            Assert.Contains(proxy.RequestLines, line => line.Contains($"127.0.0.1:{receiver.Port}/control", StringComparison.Ordinal));
            Assert.Empty(receiver.Requests);

            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:JobRadar", "Host=127.0.0.1;Port=1");
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(TelemetryIsolation.Settings(
                    new Dictionary<string, string?>
                    {
                        ["Telemetry:Langfuse:PublicKey"] = PublicKey,
                        ["Telemetry:Langfuse:SecretKey"] = SecretKey,
                        ["Telemetry:Langfuse:Endpoint"] = receiver.BaseUrl,
                    })));
                builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider()));
            });
            await using (factory)
            {
                using var client = factory.CreateClient();
                // The database is unreachable on purpose; the request's server span is exported either way.
                using var response = await client.GetAsync(HealthUri);
                await receiver.WaitUntilAsync(r =>
                {
                    factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
                    return r.Any(x => x.Path == "/v1/traces");
                });
            }
        }
        finally
        {
            HttpClient.DefaultProxy = originalProxy;
        }

        var traces = receiver.On("/v1/traces");
        Assert.NotEmpty(traces);
        var authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{PublicKey}:{SecretKey}"));
        Assert.All(traces, r => Assert.Equal(authorization, r.Headers["Authorization"]));
        Assert.DoesNotContain(proxy.RequestLines, line => line.Contains("/v1/traces", StringComparison.Ordinal));
    }
}
