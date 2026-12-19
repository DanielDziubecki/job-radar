using System.Net;
using JobRadar.Api.Logging;
using JobRadar.Core.Database;
using JobRadar.Core.Digest;
using JobRadar.Core.Health;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddJobRadarDatabase();
builder.Services.AddJobRadarSchemaReadiness();
builder.Services.AddJobRadarDigestFeedback(builder.Configuration);

// The hosting diagnostics log every request's full URL ("Request starting …?token=…"); a feedback token is a
// capability. Filter rules can be overridden per provider, so the logger factory itself caps that category at
// warnings, whatever the logging configuration says. Spans keep the default url.query redaction.
builder.Services.AddRequestUrlSafeLogging();
builder.Services.AddJobRadarTelemetry(TelemetryServiceCollectionExtensions.ApiServiceName)
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation())
    .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation());

var app = builder.Build();

// Readiness: 200 when every check is healthy (the database answers, and every migration this build contains is
// applied), 503 otherwise, so Railway keeps the previous deployment serving until the worker's migrate lands. The body carries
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

// A 👍/👎 link from a digest: verify the signed token, record the vote, answer with a small HTML page.
// Nothing here logs the token, the key or the vote.
app.MapGet("/digest/feedback", static async (
    string? token,
    HttpContext context,
    IOptions<DigestOptions> options,
    CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var key = options.Value.LinkSigningKey;
    if (string.IsNullOrWhiteSpace(key))
    {
        return FeedbackPage.Error(StatusCodes.Status503ServiceUnavailable, "Feedback is not available right now.");
    }

    if (DigestLinkToken.Verify(token, key) is not { } claims)
    {
        return FeedbackPage.Error(StatusCodes.Status400BadRequest, "This feedback link is not valid.");
    }

    // Resolved only now: the recorder's DbContext needs the connection string, which a disabled endpoint may lack.
    var recorder = context.RequestServices.GetRequiredService<IDigestFeedbackRecorder>();
    var result = await recorder.RecordAsync(claims, cancellationToken);
    return result.Outcome == DigestFeedbackOutcome.Recorded
        ? FeedbackPage.Recorded(claims.Vote, result.OfferTitle ?? string.Empty)
        : FeedbackPage.Error(StatusCodes.Status404NotFound, "This offer is no longer in any digest.");
});

await app.RunAsync();

/// <summary>Entry point, public so tests can host the app with WebApplicationFactory.</summary>
public partial class Program;

/// <summary>The minimal HTML pages of the feedback endpoint. Dynamic text is HTML-encoded; the token is never shown.</summary>
internal static class FeedbackPage
{
    private const string ContentType = "text/html; charset=utf-8";

    public static IResult Recorded(DigestVote vote, string offerTitle)
    {
        var symbol = vote == DigestVote.Up ? "👍" : "👎";
        return Results.Content(
            Page("Feedback recorded", $"<p>Recorded {symbol} for <strong>{WebUtility.HtmlEncode(offerTitle)}</strong>.</p>"),
            ContentType,
            statusCode: StatusCodes.Status200OK);
    }

    public static IResult Error(int statusCode, string message) =>
        Results.Content(Page("Feedback not recorded", $"<p>{WebUtility.HtmlEncode(message)}</p>"), ContentType, statusCode: statusCode);

    private static string Page(string title, string body) =>
        $"<!DOCTYPE html>\n<html lang=\"en\">\n<head><meta charset=\"utf-8\"><title>{title}</title></head>\n<body>\n<h1>{title}</h1>\n{body}\n</body>\n</html>\n";
}
