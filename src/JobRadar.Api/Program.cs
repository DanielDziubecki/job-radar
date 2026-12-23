using JobRadar.Api.Auth;
using JobRadar.Api.Cv;
using JobRadar.Api.Digests;
using JobRadar.Api.Localization;
using JobRadar.Api.Logging;
using JobRadar.Api.Sources;
using JobRadar.Core.Database;
using JobRadar.Core.Digest;
using JobRadar.Core.Grounding;
using JobRadar.Core.Health;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Market;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddJobRadarDatabase();
builder.Services.AddJobRadarSchemaReadiness();
builder.Services.AddJobRadarDigestFeedback(builder.Configuration);
// The owner's digest pages: the guarded reader, and Pipeline:TimeZone, the zone their dates are shown in.
builder.Services.AddJobRadarDigestReader();
builder.Services.AddJobRadarPipelineOptions(builder.Configuration);
// /profile: the guard every private read and write checks, and the clock a save is stamped with.
builder.Services.AddJobRadarPrivateDataGuard();
builder.Services.TryAddSingleton(TimeProvider.System);
// /cv and POST /profile/cv: the in-process text extractor and the one-upload-at-a-time gate.
builder.Services.AddCvUpload();
// GET /cv/offers/{offerId}/versions/{uploadId}/download: a Ready CV version rendered as a PDF on demand.
builder.Services.AddCvDownload();
// /ask: the market-question workflow (#129) with its OpenRouter step clients and prompts (#130).
builder.Services.AddJobRadarMarketQuestions(builder.Configuration);
// /offers/{id}/application: the grounded application helper (#140). Its LLM clients and prompts come from
// AddJobRadarMarketQuestions above, which calls AddJobRadarLlm and AddJobRadarPrompts (both TryAdd-safe).
builder.Services.AddJobRadarApplicationHelper();
// /sources 'Check filter': the source-filter step (#238) over the same LLM clients and prompts.
builder.Services.AddJobRadarSourceFilter();
// /sources 'Job board (by address)': board setup, test read and the pending setups kept until confirm (#266).
builder.Services.AddBoardSetupFlow(builder.Configuration);
builder.Services.AddOwnerAuthentication(builder.Configuration);
// The language: pl-PL (default) or en-GB, from app_settings for the owner and a cookie for anyone else.
builder.Services.AddAppLocalization();
builder.Services.AddRazorPages().AddViewLocalization();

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
}).AllowAnonymous();

// Every response is private to the owner or carries a capability: nothing may be cached. Registered first, so this
// OnStarting callback runs last and overrides what a handler set (the cookie and OIDC handlers set no-cache).
app.Use(static (context, next) =>
{
    context.Response.OnStarting(static state =>
    {
        ((HttpResponse)state).Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    }, context.Response);
    return next(context);
});
app.UseForwardedHeaders();
app.UseRouting();
app.UseAuthentication();
app.UseRequestLocalization();
app.UseAuthorization();

app.MapGet(
        OwnerAuthentication.SignInPath,
        static (string? returnUrl, [FromQuery(Name = OwnerAuthentication.SelectAccountQuery)] string? selectAccount) =>
            OwnerAuthentication.SignIn(returnUrl, selectAccount))
    .AllowAnonymous();
app.MapPost(OwnerAuthentication.SignOutPath, OwnerAuthentication.SignOutAsync);
app.MapCvUpload();
app.MapCvDownload();
app.MapRating();
app.MapLanguage();
app.MapRazorPages();

await app.RunAsync();

/// <summary>Entry point, public so tests can host the app with WebApplicationFactory.</summary>
public partial class Program;
