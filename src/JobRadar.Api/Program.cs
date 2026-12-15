using JobRadar.Core.Database;
using JobRadar.Core.Health;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddJobRadarDatabase();
builder.Services.AddJobRadarTelemetry(TelemetryServiceCollectionExtensions.ApiServiceName)
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation())
    .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation());

var app = builder.Build();

// Readiness: 200 when every check (the database) is healthy, 503 otherwise. The body carries
// only status names, never descriptions or exceptions, which can hold connection details.
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResultStatusCodes =
    {
        [HealthStatus.Healthy] = StatusCodes.Status200OK,
        [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
        [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
    },
    ResponseWriter = static (context, report) =>
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(HealthReportJson.Serialize(report));
    },
});

await app.RunAsync();

/// <summary>Entry point, public so tests can host the app with WebApplicationFactory.</summary>
public partial class Program;
