using System.Net;
using System.Text;
using JobRadar.Api.Tests.Support;
using Xunit.Sdk;

namespace JobRadar.Worker.Tests.Telemetry;

/// <summary>The shared canary helper: fresh canaries, and assertions that name where a canary leaked, not what surrounds it.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class TelemetryCanaryTests
{
    [Fact]
    public void TwoCanariesAreDistinct()
    {
        var first = TelemetryCanary.Create();
        var second = TelemetryCanary.Create();

        Assert.NotEqual(first.Value, second.Value);
        Assert.False(string.IsNullOrWhiteSpace(first.Value));
    }

    [Fact]
    public async Task ACanaryInAReceiverRequestBodyFailsNamingTheReceiverPathButNotTheSurroundingContent()
    {
        var canary = TelemetryCanary.Create();
        await using var receiver = new OtlpTestReceiver();
        using var client = new HttpClient();
        using var body = new ByteArrayContent(Encoding.UTF8.GetBytes($"surrounding-before {canary.Value} surrounding-after"));
        using var response = await client.PostAsync(new Uri($"{receiver.BaseUrl}/v1/anything"), body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The receiver records a request just after answering it; wait so the assertion cannot race the enqueue.
        Assert.True(await receiver.WaitUntilAsync(r => r.Count == 1), "the receiver never recorded the request");

        var failure = Assert.ThrowsAny<XunitException>(() => canary.AssertAbsentFrom(receiver));

        Assert.Contains($"{receiver.BaseUrl}/v1/anything", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("surrounding", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACanaryAbsentFromEveryRequestPasses()
    {
        var canary = TelemetryCanary.Create();
        await using var receiver = new OtlpTestReceiver();
        using var client = new HttpClient();
        using var body = new ByteArrayContent(Encoding.UTF8.GetBytes($"clean body {TelemetryCanary.Create().Value}"));
        using var response = await client.PostAsync(new Uri($"{receiver.BaseUrl}/v1/anything"), body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Wait for the recording so the absence assertion cannot pass vacuously before the request lands.
        Assert.True(await receiver.WaitUntilAsync(r => r.Count == 1), "the receiver never recorded the request");

        canary.AssertAbsentFrom(receiver);
    }

    [Fact]
    public void ACanaryInCapturedStdoutFailsNamingStdoutButNotTheSurroundingContent()
    {
        var canary = TelemetryCanary.Create();
        using var output = new CapturedConsole();
        Console.WriteLine($"surrounding-before {canary.Value} surrounding-after");

        var failure = Assert.ThrowsAny<XunitException>(() => canary.AssertAbsentFrom(output));

        Assert.Contains("stdout", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("surrounding", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACanaryAbsentFromCapturedStdoutPasses()
    {
        var canary = TelemetryCanary.Create();
        using var output = new CapturedConsole();
        Console.WriteLine("a clean line");

        canary.AssertAbsentFrom(output);
        Assert.Contains("a clean line", output.StandardOutput, StringComparison.Ordinal);
    }
}
