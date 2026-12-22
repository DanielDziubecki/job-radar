using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using UglyToad.PdfPig;

namespace JobRadar.Api.Tests.Cv;

/// <summary>
/// GET /cv/offers/{offerId}/versions/{uploadId}/download through the app's real routes against migrated Postgres:
/// each Ready version downloads as a PDF of its own approved text, before and after a CV replacement and a 👎; any
/// other version is 404; signed-out, non-owner and locked requests are refused before any cv_versions query; and a
/// download changes nothing and keeps the CV out of telemetry. Ready rows are seeded directly (the #176 payload).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class CvDownloadEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Version = "1111111111111111111111111111111111111111111111111111111111111111";

    // ---- AC1: each Ready row downloads its own approved text --------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachReadyVersionDownloadsAsANoStorePdfAttachmentOfItsOwnApprovedTextInOrder()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "two-ready");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignedInOwnerAsync(factory, google);
        await UploadCvAsync(db, browser, "original.docx", "Original upload text Zeta");
        var first = await SeedVersionAsync(db, offer, "Ready", "Alpha Engineer\nBuilt alpha pipelines\n\nAlpha closing line", "[\"Alpha\"]");
        var second = await SeedVersionAsync(db, offer, "Ready", "Beta Engineer\nShipped beta services", "[\"Beta\"]");

        using var firstResponse = await browser.GetAsync(DownloadPath(offer, first));
        using var secondResponse = await browser.GetAsync(DownloadPath(offer, second));

        AssertPdfAttachment(firstResponse);
        AssertPdfAttachment(secondResponse);
        var firstWords = PdfWords(await firstResponse.Content.ReadAsByteArrayAsync());
        var secondWords = PdfWords(await secondResponse.Content.ReadAsByteArrayAsync());
        Assert.Equal(["Alpha", "Engineer", "Built", "alpha", "pipelines", "Alpha", "closing", "line"], firstWords);
        Assert.Equal(["Beta", "Engineer", "Shipped", "beta", "services"], secondWords);
        Assert.DoesNotContain("Zeta", firstWords.Concat(secondWords));
    }

    // ---- AC2: an older version survives a CV replacement and a 👎 -------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOlderReadyVersionStillDownloadsItsSavedTextAfterACvReplacementAndAThumbsDown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "older");
        await SeedDigestAsync(db, offer);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignedInOwnerAsync(factory, google);
        var originalUpload = await UploadCvAsync(db, browser, "first.docx", "First upload text Gamma");
        await SeedVersionAsync(db, offer, "Ready", "Older approved Delta text", "[\"Delta\"]", originalUpload);
        using (var before = await browser.GetAsync(DownloadPath(offer, originalUpload)))
        {
            AssertPdfAttachment(before);
        }

        var replacement = await UploadCvAsync(db, browser, "second.docx", "Replacement upload text Omega");
        using (var down = await RateAsync(browser, "down"))
        {
            Assert.Equal(HttpStatusCode.SeeOther, down.StatusCode);
        }

        using var after = await browser.GetAsync(DownloadPath(offer, originalUpload));

        Assert.NotEqual(originalUpload, replacement);
        AssertPdfAttachment(after);
        Assert.Equal(["Older", "approved", "Delta", "text"], PdfWords(await after.Content.ReadAsByteArrayAsync()));
    }

    // ---- AC3: only an exact, usable Ready version downloads ---------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("generating")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("other-offer")]
    [InlineData("ready-null-text")]
    [InlineData("ready-blank-text")]
    public async Task AVersionThatIsNotAnExactUsableReadyRowIs404WithNoPdfOrCvText(string kind)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "target");
        var other = await SeedOfferAsync(db, "other");
        const string Text = "Private Epsilon text";
        var path = kind switch
        {
            "generating" => DownloadPath(offer, await SeedVersionAsync(db, offer, "Generating", null, null, source: Text)),
            "failed" => DownloadPath(offer, await SeedVersionAsync(db, offer, "Failed", null, null, failure: "fixture")),
            "missing" => DownloadPath(offer, Guid.NewGuid()),
            "other-offer" => DownloadPath(other, await SeedVersionAsync(db, offer, "Ready", Text, "[\"Epsilon\"]")),
            "ready-null-text" => DownloadPath(offer, await SeedVersionAsync(db, offer, "Ready", null, "[]")),
            "ready-blank-text" => DownloadPath(offer, await SeedVersionAsync(db, offer, "Ready", "  \n\t ", "[]")),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignedInOwnerAsync(factory, google);

        using var response = await browser.GetAsync(path);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentDisposition);
        Assert.NotEqual("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.False(body.AsSpan().StartsWith("%PDF"u8), "a refused download returned a PDF");
        Assert.DoesNotContain("Epsilon", Encoding.UTF8.GetString(body), StringComparison.Ordinal);
    }

    // ---- AC4: signed out, non-owner and locked are refused before any version query ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SignedOutIs401NonOwnerGoesToDeniedLockedIs503AndNoneReadsCvVersions()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "refused");
        var upload = await SeedVersionAsync(db, offer, "Ready", "Refused Theta text", "[\"Theta\"]");
        var path = DownloadPath(offer, upload);
        var sql = new CapturingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var anonymousFactory = CreateFactory(db, google, sql);
        await using var strangerFactory = CreateFactory(db, google, sql, principalEmail: "stranger@example.test");
        await using var lockedFactory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var locked = await SignedInOwnerAsync(lockedFactory, google);

        using var signedOut = await new TestBrowser(CreateClient(anonymousFactory)).GetAsync(path);
        using var denied = await new TestBrowser(CreateClient(strangerFactory)).GetAsync(path);
        using var lockedResponse = await locked.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);
        Assert.Null(signedOut.Headers.Location);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Equal("/denied", denied.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, lockedResponse.StatusCode);
        foreach (var response in new[] { signedOut, denied, lockedResponse })
        {
            Assert.Null(response.Content.Headers.ContentDisposition);
            Assert.DoesNotContain("Theta", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(sql.Commands, c => c.Contains("cv_versions", StringComparison.OrdinalIgnoreCase));
    }

    // ---- AC5: a download changes nothing, calls out nowhere and stays out of telemetry ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADownloadChangesNoStoredStateMakesNoOutboundCallAndKeepsCvContentOutOfTelemetry()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var textCanary = TelemetryCanary.Create();
        var fileCanary = TelemetryCanary.Create();
        var evidenceCanary = TelemetryCanary.Create();
        var offer = await SeedOfferAsync(db, "canary");
        await SeedDigestAsync(db, offer);
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        byte[] pdf;
        string path;
        using var output = new CapturedConsole();
        await using (var google = new FakeGoogle())
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs, spans: spans))
        {
            var browser = await SignedInOwnerAsync(factory, google);
            var upload = await UploadCvAsync(db, browser, $"{fileCanary}.docx", "Fictional uploaded CV");
            await SeedVersionAsync(db, offer, "Ready", $"Approved {textCanary}", $"[\"{evidenceCanary}\"]", upload);
            using (var down = await RateAsync(browser, "down"))
            {
                Assert.Equal(HttpStatusCode.SeeOther, down.StatusCode);
            }

            path = DownloadPath(offer, upload);
            var before = await StoredStateAsync(db);
            Assert.Contains("\"down\"", before, StringComparison.OrdinalIgnoreCase);

            using var response = await browser.GetAsync(path);
            AssertPdfAttachment(response);
            pdf = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(["Approved", textCanary.Value], PdfWords(pdf));
            Assert.Equal(before, await StoredStateAsync(db));

            await spans.WaitForAsync(s => s.Tag("url.path") == path);
            var server = Assert.Single(spans.Spans, s => s.Tag("url.path") == path);
            Assert.DoesNotContain(spans.Spans, s => s.Activity.TraceId == server.Activity.TraceId && s.Activity.Kind == ActivityKind.Client);
            Assert.True(
                await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(s => s.Attributes.GetValueOrDefault("url.path") == path)),
                "the download's server span was not exported");
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        var pdfMarkers = new[] { "%PDF", Convert.ToBase64String(pdf.AsSpan(0, 24)) };
        foreach (var canary in new[] { textCanary, fileCanary, evidenceCanary })
        {
            canary.AssertAbsentFrom(otlp);
            canary.AssertAbsentFrom(output);
            Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(text => text.Contains(canary.Value, StringComparison.Ordinal)));
        }

        foreach (var marker in pdfMarkers)
        {
            Assert.DoesNotContain(marker, output.StandardOutput + output.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(text => text.Contains(marker, StringComparison.Ordinal)));
            Assert.DoesNotContain(otlp.Requests, r => r.Body.AsSpan().IndexOf(Encoding.ASCII.GetBytes(marker)) >= 0);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private sealed record SeededOffer(long Id, string Title);

    private static string DownloadPath(SeededOffer offer, Guid upload) => $"/cv/offers/{offer.Id}/versions/{upload:D}/download";

    private static void AssertPdfAttachment(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        var disposition = response.Content.Headers.ContentDisposition;
        Assert.NotNull(disposition);
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal("tailored-cv.pdf", disposition.FileName?.Trim('"'));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    private static string[] PdfWords(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return [.. document.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text)];
    }

    private static async Task<TestBrowser> SignedInOwnerAsync(WebApplicationFactory<Program> factory, FakeGoogle google)
    {
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        return browser;
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<form class=\"rate\" method=\"post\" action=\"(?<action>[^\"]+)\"")]
    private static partial Regex RatingAction();

    private static async Task<string> TokenAsync(TestBrowser browser, string path)
    {
        using var response = await browser.GetAsync(path);
        var match = AntiforgeryField().Match(await response.Content.ReadAsStringAsync());
        Assert.True(match.Success, $"{path} carries no antiforgery token");
        return WebUtility.HtmlDecode(match.Groups["value"].Value);
    }

    /// <summary>Uploads a DOCX through POST /profile/cv, as the /cv page does; returns the stored upload id.</summary>
    private static async Task<Guid> UploadCvAsync(string db, TestBrowser browser, string fileName, string text)
    {
        var token = await TokenAsync(browser, "/cv");
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(CvFixtures.Docx(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        content.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/profile/cv", UriKind.Relative)) { Content = content };
        using var response = await browser.SendAsync(request, new Dictionary<string, string> { ["RequestVerificationToken"] = token });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await CurrentUploadAsync(db);
    }

    private static async Task<Guid> CurrentUploadAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT upload_id FROM owner_cv", connection);
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync());
    }

    /// <summary>Rates the latest digest's only item through its form, as the digest page does.</summary>
    private static async Task<HttpResponseMessage> RateAsync(TestBrowser browser, string vote)
    {
        using var page = await browser.GetAsync("/digests/latest");
        var html = await page.Content.ReadAsStringAsync();
        var action = Assert.Single(RatingAction().Matches(html)).Groups["action"].Value;
        var token = WebUtility.HtmlDecode(AntiforgeryField().Match(html).Groups["value"].Value);
        return await browser.PostFormAsync(action, [new("__RequestVerificationToken", token), new("vote", vote)]);
    }

    private static async Task<SeededOffer> SeedOfferAsync(string db, string label)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{externalId}}", "content": "Made-up offer for tests." }""";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var title = $"Synthetic Engineer {label} {Guid.NewGuid():N}";
        await using var context = PostgresContainerFixture.NewContext(db);
        var raw = new RawOffer("fixture", externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        var offer = new Offer(title, $"https://example.test/offers/{externalId}", raw.Id) { Company = "Acme Synthetic", DedupGroupId = Guid.NewGuid() };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        return new SeededOffer(offer.Id, title);
    }

    private static async Task SeedDigestAsync(string db, SeededOffer offer)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var digest = new Core.Storage.Digest(DateTimeOffset.UtcNow, Version);
        digest.Add(offer.Id, 80, new DigestItemSnapshot(offer.Title, null, "https://example.test/offer", [], "Fictional fit.", []));
        context.Digests.Add(digest);
        await context.SaveChangesAsync();
    }

    /// <summary>Inserts one cv_versions row as #176 defines it; returns its upload id.</summary>
    private static async Task<Guid> SeedVersionAsync(
        string db, SeededOffer offer, string status, string? result, string? evidence, Guid? upload = null, string? source = null, string? failure = null)
    {
        var uploadId = upload ?? Guid.NewGuid();
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO cv_versions (offer_id, upload_id, status, queued_at, source_text, result_text, evidence, attempts, failure_reason)
            VALUES (@offer, @upload, @status, now(), @source, @result, @evidence::jsonb, 1, @failure);
            """, connection);
        command.Parameters.AddWithValue("offer", offer.Id);
        command.Parameters.AddWithValue("upload", uploadId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("source", (object?)source ?? DBNull.Value);
        command.Parameters.AddWithValue("result", (object?)result ?? DBNull.Value);
        command.Parameters.AddWithValue("evidence", (object?)evidence ?? DBNull.Value);
        command.Parameters.AddWithValue("failure", (object?)failure ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
        return uploadId;
    }

    /// <summary>The stored CV, every version and every rating, as one JSON text.</summary>
    private static async Task<string> StoredStateAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT jsonb_build_object(
                'cv', (SELECT jsonb_agg(to_jsonb(c) ORDER BY c.id) FROM owner_cv c),
                'versions', (SELECT jsonb_agg(to_jsonb(v) ORDER BY v.offer_id, v.upload_id) FROM cv_versions v),
                'ratings', (SELECT jsonb_agg(to_jsonb(f) ORDER BY f.digest_item_id) FROM digest_feedback f))::text;
            """, connection);
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with staging markers and the flag, so the guard is open unless
    /// <paramref name="railway"/> says otherwise. Every outbound setting (LLM, Langfuse, OTLP) is blank unless given.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        CapturingCommandInterceptor? sql = null,
        FixedEnvironmentVariables? railway = null,
        string? principalEmail = null,
        OtlpTestReceiver? otlp = null,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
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
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                spans?.AttachTo(services);
                if (sql is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
                }

                if (principalEmail is not null)
                {
                    services.AddSingleton<IStartupFilter>(new TestPrincipal(principalEmail));
                }
            });
        });

    /// <summary>Signs every request in as an authenticated, verified <paramref name="email"/> that is not the owner.</summary>
    private sealed class TestPrincipal(string email) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", email), new Claim("email_verified", "true")], "Test"));
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
