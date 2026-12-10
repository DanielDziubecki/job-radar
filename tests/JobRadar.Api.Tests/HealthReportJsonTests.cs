using System.Text.Json;
using JobRadar.Core.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Api.Tests;

public sealed class HealthReportJsonTests
{
    [Fact]
    public void WritesOnlyOverallStatusAndPerCheckStatusNamesEvenWhenEntriesCarryDetails()
    {
        var entry = new HealthReportEntry(
            HealthStatus.Unhealthy,
            description: "Host=db.internal;Password=hunter2",
            duration: TimeSpan.FromSeconds(1),
            exception: new InvalidOperationException("Npgsql Timeout hunter2"),
            data: new Dictionary<string, object> { ["connection"] = "hunter2" });
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry> { ["database"] = entry },
            TimeSpan.FromSeconds(1));

        var json = HealthReportJson.Serialize(report);

        Assert.Equal("""{"status":"Unhealthy","checks":{"database":"Unhealthy"}}""", json);
    }

    [Fact]
    public void WritesHealthyStatusForAHealthyReport()
    {
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["database"] = new(HealthStatus.Healthy, null, TimeSpan.Zero, null, null),
            },
            TimeSpan.Zero);

        using var document = JsonDocument.Parse(HealthReportJson.Serialize(report));

        Assert.Equal("Healthy", document.RootElement.GetProperty("status").GetString());
        Assert.Equal("Healthy", document.RootElement.GetProperty("checks").GetProperty("database").GetString());
    }
}
