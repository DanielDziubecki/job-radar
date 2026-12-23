using System.Diagnostics;
using System.Net;
using System.Text;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests;

/// <summary>
/// The API host's telemetry carries no content: exception messages and stacks, EF parameters, request and response
/// bodies and framework log values never reach exported spans, exported logs or stdout, while exception types and
/// response status codes still do. The host runs on loopback Kestrel in Production, the real request path.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class ContentFreeTelemetryTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Placeholder = "[omitted]";
    private const string StackFramePrefix = "   at ";
    private const string ThrowPath = "/content-free-test/throw";
    private const string EchoPath = "/content-free-test/echo";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnhandledRequestExceptionExportsOnlyItsTypeAndNeverItsMessageOrStack()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), langfuse, otlp, canary.Value, responseCanary: string.Empty);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(new Uri(ThrowPath, UriKind.Relative));
            Assert.Equal(500, (int)response.StatusCode);
        }

        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.True(await receiver.WaitUntilAsync(r => ServerSpans(r, ThrowPath).Any()), "the failed server span was not exported");
            var span = Assert.Single(ServerSpans(receiver.Requests, ThrowPath));
            Assert.Equal(2UL, span.StatusCode); // STATUS_CODE_ERROR
            var errorType = span.Attributes.TryGetValue("error.type", out var value) ? value.Text : span.StatusMessage;
            Assert.Contains(nameof(InvalidOperationException), errorType, StringComparison.Ordinal);
        }

        Assert.True(await otlp.WaitUntilAsync(r => FailureLogs(r).Any()), "no failure log record was exported");
        var failure = Assert.Single(FailureLogs(otlp.Requests), l => l.SeverityNumber == Otlp.SeverityError);
        Assert.Contains(nameof(InvalidOperationException), failure.Attributes["exception.type"].Text, StringComparison.Ordinal);
        Assert.All(FailureLogs(otlp.Requests), l =>
        {
            Assert.False(l.Attributes.ContainsKey("exception.message"));
            Assert.False(l.Attributes.ContainsKey("exception.stacktrace"));
        });

        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
        AssertAbsent(nameof(ThrowFromContentFreeTelemetryRoute), output, langfuse, otlp);
        AssertAbsent(StackFramePrefix, output, langfuse, otlp);
        Assert.Contains(output.Lines, line => line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RequestAndResponseBodiesNeverReachTelemetryWhileTheStatusCodeIsRecorded()
    {
        var jsonCanary = TelemetryCanary.Create();
        var formCanary = TelemetryCanary.Create();
        var responseCanary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), langfuse, otlp, exceptionCanary: string.Empty, responseCanary.Value);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var json = new StringContent($"{{\"note\":\"{jsonCanary.Value}\"}}", Encoding.UTF8, "application/json");
            using var jsonResponse = await client.PostAsync(new Uri(EchoPath, UriKind.Relative), json);
            using var form = new FormUrlEncodedContent([new KeyValuePair<string, string>("note", formCanary.Value)]);
            using var formResponse = await client.PostAsync(new Uri(EchoPath, UriKind.Relative), form);

            Assert.Equal(200, (int)jsonResponse.StatusCode);
            Assert.Equal(200, (int)formResponse.StatusCode);
            Assert.Contains(responseCanary.Value, await jsonResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains(responseCanary.Value, await formResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.True(await receiver.WaitUntilAsync(r => ServerSpans(r, EchoPath).Count() == 2), "the echo server spans were not exported");
            Assert.All(ServerSpans(receiver.Requests, EchoPath), span => Assert.Equal("200", span.Attributes["http.response.status_code"].Text));
        }

        foreach (var canary in new[] { jsonCanary, formCanary, responseCanary })
        {
            canary.AssertAbsentFrom(langfuse, otlp);
            canary.AssertAbsentFrom(output);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEfQueryParameterNeverReachesTelemetryWhileTheExecutedCommandIsStillLogged()
    {
        var canary = TelemetryCanary.Create();
        var database = await postgres.CreateMigratedDatabaseAsync();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        using var output = new CapturedConsole();
        var factory = CreateFactory(database, langfuse, otlp, string.Empty, string.Empty, logs);
        await using (factory)
        {
            factory.StartServer();
            using var scope = factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            var title = canary.Value;
            var found = await context.Offers.Where(o => o.Title == title).ToListAsync();
            Assert.Empty(found);

            // Sensitive-data logging stays off in the resolved options, independently of what the sinks strip.
            Assert.False(context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.IsSensitiveDataLoggingEnabled ?? false);
        }

        Assert.True(await otlp.WaitUntilAsync(r => ExecutedCommandLogs(r).Any()), "no executed-command log record was exported");
        // The unfiltered collecting provider never saw the parameter either: EF sensitive-data and Npgsql parameter logging are off.
        Assert.Contains(logs.Entries, e => e.Category == DbLoggerCategory.Database.Command.Name && e.Message.StartsWith("Executed DbCommand", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(text => text.Contains(canary.Value, StringComparison.Ordinal)));
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FrameworkCategoryStringValuesAreReplacedWhileTheTemplateAndSeverityAreKept()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        string[] categories = ["Microsoft.Test.Canary", "System.Test.Canary", "Npgsql.Test.Canary"];
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), langfuse, otlp, string.Empty, string.Empty);
        await using (factory)
        {
            factory.StartServer();
            var loggers = factory.Services.GetRequiredService<ILoggerFactory>();
            foreach (var category in categories)
            {
                LogStructured(loggers.CreateLogger(category), LogLevel.Warning, "Framework entry {Detail}", ("Detail", $"value {canary.Value}"));
            }
        }

        Assert.True(
            await otlp.WaitUntilAsync(r => categories.All(c => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.ScopeName == c))),
            "the framework log records were not exported");
        foreach (var category in categories)
        {
            var record = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), l => l.ScopeName == category);
            Assert.Equal("Framework entry {Detail}", record.Body);
            Assert.Equal(13UL, record.SeverityNumber); // SEVERITY_NUMBER_WARN
            Assert.Equal(Placeholder, record.Attributes["Detail"].Text);
        }

        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AJobRadarCategoryKeepsItsCleanStringValueUnchanged()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var value = $"clean value {Guid.NewGuid():N}";
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), langfuse, otlp, string.Empty, string.Empty);
        await using (factory)
        {
            factory.StartServer();
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JobRadar.Api.Tests.ContentFree");
            LogStructured(logger, LogLevel.Information, "JobRadar entry {Detail}", ("Detail", value));
        }

        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body == "JobRadar entry {Detail}")),
            "the JobRadar log record was not exported");
        var record = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), l => l.Body == "JobRadar entry {Detail}");
        Assert.Equal(value, record.Attributes["Detail"].Text);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConsoleScopesNeverCarryContentToStdoutWhileOtherProvidersStillSeeThem()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        using var output = new CapturedConsole();
        var factory = CreateFactory(
            await postgres.GetConnectionStringAsync(), langfuse, otlp, string.Empty, string.Empty, logs,
            new Dictionary<string, string?> { ["Logging:Console:IncludeScopes"] = "true" });
        await using (factory)
        {
            factory.StartServer();
            var loggers = factory.Services.GetRequiredService<ILoggerFactory>();
            foreach (var category in new[] { "Microsoft.Test.Scoped", "JobRadar.Api.Tests.Scoped" })
            {
                var logger = loggers.CreateLogger(category);
                using (DetailScope(logger, $"scope {canary.Value}"))
                {
                    LogStructured(logger, LogLevel.Warning, "Scoped entry {Count}", ("Count", 1));
                }
            }
        }

        Assert.Contains(output.Lines, line => line.Contains("Scoped entry 1", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Category == "Microsoft.Test.Scoped" && (e.Scopes ?? []).Any(s => s.Contains(canary.Value, StringComparison.Ordinal)));
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SignInProtocolValuesNeverReachLogsScopesExceptionsConsoleSpansOrOtlpOnSuccessOrFailure()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        using var output = new CapturedConsole();
        var forbidden = new List<string> { SyntheticAuth.ClientCredential };
        var factory = CreateFactory(
            await postgres.GetConnectionStringAsync(), langfuse, otlp, string.Empty, string.Empty, logs,
            new Dictionary<string, string?> { ["Logging:Console:IncludeScopes"] = "true" },
            services =>
            {
                google.AttachTo(services);
                spans.AttachTo(services);
            });
        await using (factory)
        {
            factory.StartServer();
            using var probe = factory.CreateClient();
            // Straight to the loopback Kestrel port: no proxy, no redirects, cookies kept by the test browser.
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{probe.BaseAddress!.Port}"),
            };

            // A successful sign-in: challenge, GET callback with code and state in the query, backchannel exchange.
            var owner = new TestBrowser(client);
            var success = await GoogleSignIn.RunAsync(owner, google, SyntheticAuth.OwnerEmail);
            using (success.Callback)
            {
                Assert.Equal(HttpStatusCode.Redirect, success.Callback.StatusCode);
                Assert.Equal("/", success.Callback.Headers.Location?.OriginalString);
            }

            // The successful sign-in issued a usable session: with its auth cookie an unknown route is the owner's 404,
            // where a signed-out request would be redirected to /signin. (Pages render an antiforgery token, which
            // needs https; this loopback host is plain http.)
            Assert.True(owner.Cookies.ContainsKey("JobRadar.Auth"), "the successful callback set no auth cookie");
            using (var signedIn = await owner.GetAsync("/no-such-route"))
            {
                Assert.Equal(HttpStatusCode.NotFound, signedIn.StatusCode);
            }

            forbidden.AddRange([success.Code, success.State]);

            // A failing exchange: the token endpoint answers 400 with an error body that echoes the code.
            google.FailTokenExchange = true;
            var failed = await GoogleSignIn.RunAsync(new TestBrowser(client), google, SyntheticAuth.OwnerEmail);
            using (failed.Callback)
            {
                Assert.Equal("/denied", failed.Callback.Headers.Location?.OriginalString);
            }

            forbidden.AddRange([failed.Code, failed.State]);

            // A provider error in the callback query.
            var refused = await GoogleSignIn.RunAsync(new TestBrowser(client), google, SyntheticAuth.OwnerEmail, tamper: (_, state) =>
                $"error=server_error&error_description=echo+{Uri.EscapeDataString(state)}&state={Uri.EscapeDataString(state)}");
            using (refused.Callback)
            {
                Assert.Equal("/denied", refused.Callback.Headers.Location?.OriginalString);
            }

            forbidden.AddRange([refused.Code, refused.State]);
            forbidden.AddRange(google.IssuedTokens);

            await spans.WaitForAsync(_ => CallbackServerSpans(spans).Count >= 3 && TokenClientSpans(spans, google).Count >= 2);
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        // First prove the sign-in telemetry was produced and reached every sink.
        Assert.NotEmpty(google.IssuedTokens);
        Assert.Equal(2, google.Requests.Count(r => r.Path == "/token"));
        Assert.Equal(3, CallbackServerSpans(spans).Count);
        Assert.Equal(2, TokenClientSpans(spans, google).Count);
        Assert.Contains(spans.Spans, s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == "/signin");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.True(
                await receiver.WaitUntilAsync(r => ServerSpans(r, "/signin-oidc").Count() == 3 && TokenSpans(r, google).Count() == 2),
                "the callback and token-exchange spans were not exported");
        }

        // The failed exchange's diagnostic, identified by its safe category, event and severity, reached the raw
        // logger, the console and OTLP, each carrying the original exception type and nothing more.
        var protocolFailure = Assert.Single(logs.Entries, e =>
            e.Category == OpenIdConnectHandlerCategory && e.EventId.Id == ExceptionProcessingMessageEvent && e.Level == LogLevel.Error);
        Assert.Equal(ProtocolExceptionType, protocolFailure.Exception?.Message);
        Assert.Contains(output.Lines, line => line.StartsWith($"fail: {OpenIdConnectHandlerCategory}[{ExceptionProcessingMessageEvent}]", StringComparison.Ordinal));
        Assert.Contains(output.Lines, line => line.Trim() == ProtocolExceptionType);
        Assert.True(
            await otlp.WaitUntilAsync(r => ProtocolFailureLogs(r).Any()),
            "the sign-in failure diagnostic was not exported");
        var exported = Assert.Single(ProtocolFailureLogs(otlp.Requests));
        Assert.Equal(ProtocolExceptionType, exported.Attributes[ContentFreeLogging.ExceptionTypeAttribute].Text);

        // Then: none of the protocol values anywhere.
        foreach (var entry in logs.Entries)
        {
            foreach (var text in entry.AllText())
            {
                Assert.All(forbidden, value => Assert.False(
                    text.Contains(value, StringComparison.Ordinal),
                    $"a protocol value reached a {entry.Category} {entry.Level} log entry"));
            }
        }

        foreach (var span in spans.Spans)
        {
            var texts = span.Activity.TagObjects.Select(t => $"{t.Key}={t.Value}")
                .Append(span.Activity.DisplayName)
                .Append(span.Activity.StatusDescription ?? string.Empty)
                .Concat(span.Activity.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name} {t.Key}={t.Value}")));
            foreach (var text in texts)
            {
                Assert.All(forbidden, value => Assert.False(text.Contains(value, StringComparison.Ordinal), $"a protocol value reached span {span.Activity.DisplayName}"));
            }
        }

        foreach (var value in forbidden)
        {
            AssertAbsent(value, output, langfuse, otlp);
        }
    }

    private const string OpenIdConnectHandlerCategory = "Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectHandler";

    /// <summary>OpenIdConnectHandler's "Exception occurred while processing message." event.</summary>
    private const int ExceptionProcessingMessageEvent = 17;

    private const string ProtocolExceptionType = "Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectProtocolException";

    private static IEnumerable<Otlp.DetailedLog> ProtocolFailureLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.ScopeName == OpenIdConnectHandlerCategory
                && l.SeverityNumber == Otlp.SeverityError
                && l.Body == "Exception occurred while processing message."
                && l.Attributes.ContainsKey(ContentFreeLogging.ExceptionTypeAttribute));

    private static List<CapturedSpan> CallbackServerSpans(InMemorySpans spans) =>
        spans.Spans.Where(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == "/signin-oidc").ToList();

    private static List<CapturedSpan> TokenClientSpans(InMemorySpans spans, FakeGoogle google) =>
        spans.Spans.Where(s => s.Activity.Kind == ActivityKind.Client && s.Tag("server.port") == google.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();

    private static IEnumerable<Otlp.DetailedSpan> TokenSpans(IEnumerable<OtlpRequest> requests, FakeGoogle google) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces"))
            .Where(s => s.Attributes.TryGetValue("server.port", out var port) && port.Text == google.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static readonly Func<ILogger, string, IDisposable?> DetailScope = LoggerMessage.DefineScope<string>("Scope {Detail}");

    private static IEnumerable<Otlp.DetailedSpan> ServerSpans(IEnumerable<OtlpRequest> requests, string path) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces"))
            .Where(s => s.Attributes.TryGetValue("url.path", out var value) && value.Text == path);

    private static IEnumerable<Otlp.DetailedLog> FailureLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.Attributes.ContainsKey("exception.type"));

    private static IEnumerable<Otlp.DetailedLog> ExecutedCommandLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.ScopeName == DbLoggerCategory.Database.Command.Name && l.Body.StartsWith("Executed DbCommand", StringComparison.Ordinal));

    private static void AssertAbsent(string text, CapturedConsole output, params OtlpTestReceiver[] receivers)
    {
        Assert.False(output.StandardOutput.Contains(text, StringComparison.Ordinal), $"'{text}' was found in captured stdout");
        Assert.False(output.StandardError.Contains(text, StringComparison.Ordinal), $"'{text}' was found in captured stderr");
        var bytes = Encoding.UTF8.GetBytes(text);
        foreach (var receiver in receivers)
        {
            Assert.DoesNotContain(receiver.Requests, r => r.Body.AsSpan().IndexOf(bytes) >= 0);
        }
    }

    private static void LogStructured(ILogger logger, LogLevel level, string template, params (string Key, object? Value)[] properties)
    {
        var state = properties
            .Select(p => new KeyValuePair<string, object?>(p.Key, p.Value))
            .Append(new KeyValuePair<string, object?>("{OriginalFormat}", template))
            .ToList();
        logger.Log(level, default, state, null, (s, _) => string.Join(' ', s.Select(p => Convert.ToString(p.Value, System.Globalization.CultureInfo.InvariantCulture))));
    }

    /// <summary>
    /// The API on loopback Kestrel in Production, exporting to Langfuse and the generic OTLP receiver at Trace, with two
    /// test-only routes in front of the app: one that throws a canary-carrying exception and one that reads the body
    /// and answers with the response canary.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        OtlpTestReceiver langfuse,
        OtlpTestReceiver otlp,
        string exceptionCanary,
        string responseCanary,
        CollectingLoggerProvider? logs = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        Action<IServiceCollection>? testServices = null)
    {
        var keys = SyntheticLangfuseKeys.Create("content-free-api");
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
            {
                [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
                [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
                [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
                [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
                ["Logging:LogLevel:Default"] = "Trace",
                // The shipped settings cap these at Warning (#358); this host opts back in to see the executed-command lines.
                ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Trace",
                ["Logging:LogLevel:Npgsql"] = "Trace",
            }.Concat(extraSettings ?? new Dictionary<string, string?>()).ToDictionary())));
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestRoutes(exceptionCanary, responseCanary));
                testServices?.Invoke(services);
            });
        });
        // UseKestrel(0) leaves Kestrel's default localhost:5000 endpoint, a fixed port shared with any
        // concurrent test run; an explicit 127.0.0.1:0 binds a truly dynamic loopback port.
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return factory;
    }

    /// <summary>The method name that must never reach telemetry: it would show up only in a stack trace.</summary>
    private static void ThrowFromContentFreeTelemetryRoute(string canary) =>
        throw new InvalidOperationException($"route failed: {canary}");

    private sealed class TestRoutes(string exceptionCanary, string responseCanary) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path == ThrowPath)
                {
                    ThrowFromContentFreeTelemetryRoute(exceptionCanary);
                }

                if (context.Request.Path == EchoPath && HttpMethods.IsPost(context.Request.Method))
                {
                    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync(context.RequestAborted);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync($"received {body.Length} chars; {responseCanary}", context.RequestAborted);
                    return;
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }
}
