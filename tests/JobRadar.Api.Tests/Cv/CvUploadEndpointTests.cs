using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Cv;

/// <summary>
/// GET /cv and POST /profile/cv through the app's real routes on loopback Kestrel against Postgres: owner sign-in, the
/// private-data guard, the antiforgery header, the one-upload gate, the size limits, the extraction timeout, the single
/// owner_cv row, no temp files and content-free telemetry. A server-side counter records how many body bytes the app
/// read for each upload, so "refused without reading the body" is observed, not assumed.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class CvUploadEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const int MaxFileBytes = 5_242_880;
    private const long MaxRequestBytes = MaxFileBytes + 65_536L;
    private const string UploadIdHeader = "X-Test-Upload-Id";

    // ---- AC1: a PDF upload stores one row and /cv shows it ----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUploadedPdfIsStoredAsTheOneRowAndCvShowsItsNameTypeSizeAndDate()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "en");
        var pdf = CvFixtures.Pdf("Fictional engineer builds synthetic pipelines");

        using var upload = await host.UploadAsync("fictional-cv.pdf", pdf);
        var answer = JsonDocument.Parse(await upload.Content.ReadAsStringAsync()).RootElement;
        using var page = await host.Owner.GetAsync("/cv");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        Assert.Equal("stored", answer.GetProperty("status").GetString());
        var uploadedAt = answer.GetProperty("uploadedAt").GetDateTimeOffset();
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal(pdf, row.Content);
        Assert.Equal("fictional-cv.pdf", row.FileName);
        Assert.Equal("Pdf", row.ContentType);
        Assert.Equal(pdf.LongLength, row.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(pdf)), row.Sha256);
        Assert.Contains("Fictional engineer builds synthetic pipelines", row.ExtractedText, StringComparison.Ordinal);
        Assert.Equal(uploadedAt, row.UploadedAt);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains(">fictional-cv.pdf</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Type</dt><dd>PDF</dd>", html, StringComparison.Ordinal);
        Assert.Contains($"<dt>Size</dt><dd>{EnglishSizeText(pdf.LongLength)}</dd>", html, StringComparison.Ordinal);
        Assert.Contains(uploadedAt.UtcDateTime.ToString("d MMM yyyy, HH:mm", English) + " UTC", html, StringComparison.Ordinal);
    }

    // ---- AC2: a DOCX upload replaces the PDF ------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondUploadReplacesTheStoredPdfWithTheDocx()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        await SetLanguageAsync(db, "en");
        using (var first = await host.UploadAsync("first.pdf", CvFixtures.Pdf("Fictional first version")))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var before = Assert.Single(await RowsAsync(db));
        var docx = CvFixtures.Docx("Made-up second version with imaginary skills");

        using var second = await host.UploadAsync("second-version.docx", docx);
        using var page = await host.Owner.GetAsync("/cv");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal("Docx", row.ContentType);
        Assert.Equal("second-version.docx", row.FileName);
        Assert.Equal(docx, row.Content);
        Assert.Contains("Made-up second version with imaginary skills", row.ExtractedText, StringComparison.Ordinal);
        Assert.True(row.UploadedAt > before.UploadedAt, "the replacing upload kept the earlier upload time");
        Assert.Contains(">second-version.docx</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Type</dt><dd>DOCX</dd>", html, StringComparison.Ordinal);
        Assert.Contains($"<dt>Size</dt><dd>{EnglishSizeText(docx.LongLength)}</dd>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("first.pdf", html, StringComparison.Ordinal);
    }

    // ---- AC3: bad files are refused with a fixed code and leave the row unchanged ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WrongRenamedCorruptAndTextlessFilesAreRefusedWithAFixedCodeAndLeaveTheCvUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        using (var seed = await host.UploadAsync("kept.pdf", CvFixtures.Pdf("Fictional kept version")))
        {
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        }

        var before = await RowJsonAsync(db);
        var pdf = CvFixtures.Pdf("Fictional text that gets cut off");
        (string Name, byte[] Content, string Reason)[] cases =
        [
            ("notes.txt", Encoding.UTF8.GetBytes("Plain fictional text."), "unsupported_type"),
            ("photo.png", CvFixtures.Png(), "unsupported_type"),
            ("program.pdf", CvFixtures.Executable(), "unsupported_type"),
            ("renamed.pdf", CvFixtures.Docx("Fictional text."), "unsupported_type"),
            ("truncated.pdf", pdf.AsSpan(0, 40).ToArray(), "malformed"),
            ("corrupt.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\nnot a real pdf body"), "malformed"),
            ("no-document.docx", CvFixtures.ZipWithout("word/document.xml"), "unsupported_type"),
            ("blank.pdf", CvFixtures.BlankPdf(), "no_text"),
            ("whitespace.docx", CvFixtures.Docx("   \t  "), "no_text"),
        ];

        foreach (var (name, content, reason) in cases)
        {
            using var response = await host.UploadAsync(name, content);
            var body = await response.Content.ReadAsStringAsync();

            Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{name} answered {(int)response.StatusCode}");
            Assert.Equal(reason, JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
            Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
            Assert.Equal(before, await RowJsonAsync(db));
        }
    }

    // ---- AC4: the 5 MB file limit and the request limit ------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFileOfExactlyFiveMegabytesReachesTheExtractor()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var extractor = new RecordingExtractor();
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor);

        using var response = await host.UploadAsync("exact.pdf", PdfShaped(MaxFileBytes));

        Assert.NotEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(1, extractor.Calls);
        Assert.Equal(MaxFileBytes, extractor.LastLength);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OversizedUploadsAre413StopReadingAtTheLimitAndNeverReachTheExtractor()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var extractor = new RecordingExtractor();
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor);
        await SeedThroughSqlAsync(db);

        var before = await RowJsonAsync(db);

        // One byte over, chunked: the probe finds the extra byte and reading stops.
        var oneOver = await host.UploadAsync("one-over.pdf", PdfShaped(MaxFileBytes + 1), chunked: true);
        // Over by 30 KB, chunked, yet inside the request limit (so only the app's own buffer cap can refuse it): the file
        // part keeps going after the overflow byte, and the app stops after its probe.
        var farOver = await host.UploadAsync("far-over.pdf", PdfShaped(MaxFileBytes + 30_000), chunked: true);
        // A file within its limit, but the request crosses the request limit through multipart framing.
        var envelope = await host.UploadAsync("small.pdf", CvFixtures.Pdf("Fictional text."), chunked: true, padding: (int)MaxRequestBytes);
        // A declared Content-Length over the request limit: refused before any read. The client waits for 100-continue,
        // as a well-behaved one does, so it gets the 413 instead of a broken pipe while it still sends.
        var declared = await host.UploadAsync("declared.pdf", PdfShaped((int)MaxRequestBytes + 1), await host.TokenAsync(), expectContinue: true);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oneOver.Response.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, farOver.Response.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, envelope.Response.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.Response.StatusCode);
        // The one-over case is the boundary check: its whole body fits under this bound, so it can't show that reading
        // stopped. The far-over case below is the proof that the app stops after its probe.
        Assert.InRange(host.BytesRead(oneOver.Id), MaxFileBytes + 1, MaxFileBytes + 8_192);
        // The app's last read is the probe, plus at most MultipartReader's 4 KB buffer of read-ahead and the part headers.
        Assert.InRange(host.BytesRead(farOver.Id), MaxFileBytes + 1, MaxFileBytes + 8_192);
        Assert.InRange(host.BytesRead(envelope.Id), 1, MaxRequestBytes);
        Assert.Equal(0, host.BytesRead(declared.Id));
        foreach (var upload in new[] { oneOver, farOver, envelope, declared })
        {
            var body = await upload.Response.Content.ReadAsStringAsync();
            Assert.Equal("too_large", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        }

        Assert.Equal(0, extractor.Calls);
        Assert.Equal(before, await RowJsonAsync(db));
        foreach (var upload in new[] { oneOver, farOver, envelope, declared })
        {
            upload.Response.Dispose();
        }
    }

    // ---- AC5: an extraction that never finishes times out after 10 s and keeps the CV ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnExtractionThatNeverFinishesIs422TimeoutKeepsTheCvAndFreesTheSlot()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var extractor = new BlockingExtractor(blockFirstCallOnly: true);
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor, time: time);
        await SeedThroughSqlAsync(db);

        var before = await RowJsonAsync(db);

        var pending = host.UploadAsync("stalls.pdf", CvFixtures.Pdf("Fictional stalled text"));
        Assert.True(extractor.Entered.Wait(TimeSpan.FromSeconds(30)), "the extractor was never called");
        using (var health = await host.Owner.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        while (!pending.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(11));
            await Task.WhenAny(pending, Task.Delay(50));
        }

        using var timedOut = await pending;
        using var next = await host.UploadAsync("next.pdf", CvFixtures.Pdf("Fictional next text"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, timedOut.StatusCode);
        Assert.Equal("timeout", JsonDocument.Parse(await timedOut.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());
        Assert.NotEqual(HttpStatusCode.TooManyRequests, next.StatusCode);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        extractor.Release();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ATimedOutUploadLeavesThePreviousCvUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var extractor = new BlockingExtractor(blockFirstCallOnly: true);
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor, time: time);
        await SeedThroughSqlAsync(db);

        var before = await RowJsonAsync(db);

        var pending = host.UploadAsync("stalls.pdf", CvFixtures.Pdf("Fictional stalled text"));
        Assert.True(extractor.Entered.Wait(TimeSpan.FromSeconds(30)), "the extractor was never called");
        while (!pending.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(11));
            await Task.WhenAny(pending, Task.Delay(50));
        }

        using var timedOut = await pending;

        Assert.Equal(HttpStatusCode.UnprocessableEntity, timedOut.StatusCode);
        Assert.Equal(before, await RowJsonAsync(db));
        extractor.Release();
    }

    // ---- AC6: the antiforgery header is required, and read before the body ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMissingBlankInvalidOrFormOnlyTokenIs400WithoutReadingTheBody()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var extractor = new RecordingExtractor();
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor);
        await SeedThroughSqlAsync(db);

        var before = await RowJsonAsync(db);
        var pdf = CvFixtures.Pdf("Fictional text.");
        var token = await host.TokenAsync();

        var missing = await host.UploadAsync("a.pdf", pdf, token: null);
        var blank = await host.UploadAsync("b.pdf", pdf, token: "   ");
        var invalid = await host.UploadAsync("c.pdf", pdf, token: "not-a-valid-token");
        var formOnly = await host.UploadAsync("d.pdf", pdf, token: null, formToken: token);

        foreach (var upload in new[] { missing, blank, invalid, formOnly })
        {
            Assert.Equal(HttpStatusCode.BadRequest, upload.Response.StatusCode);
            Assert.Equal(0, host.BytesRead(upload.Id));
            upload.Response.Dispose();
        }

        Assert.Equal(0, extractor.Calls);
        Assert.Equal(before, await RowJsonAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SignOutWithAValidFormTokenStillSignsOut()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var host = await CvHost.StartAsync(db, google);
        var token = await host.TokenAsync();

        using var signOut = await host.Owner.PostFormAsync("/signout", [new("__RequestVerificationToken", token)]);
        using var after = await host.Owner.GetAsync("/cv");

        Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
        Assert.Equal("/", signOut.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.StartsWith("/signin", after.Headers.Location?.OriginalString, StringComparison.Ordinal);
    }

    // ---- AC7: one upload at a time ----------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondUploadWhileOneIsInProgressIs429WithoutReadingItsBody()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        using var extractor = new BlockingExtractor(blockFirstCallOnly: true);
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor);
        var token = await host.TokenAsync();

        var first = host.UploadAsync("first.pdf", CvFixtures.Pdf("Fictional first text"), token: token);
        Assert.True(extractor.Entered.Wait(TimeSpan.FromSeconds(30)), "the first upload never reached the extractor");
        var second = await host.UploadAsync("second.pdf", CvFixtures.Pdf("Fictional second text"), token: token);
        extractor.Release();
        using var firstResponse = (await first).Response;

        Assert.Equal(HttpStatusCode.TooManyRequests, second.Response.StatusCode);
        Assert.Equal(0, host.BytesRead(second.Id));
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal("first.pdf", Assert.Single(await RowsAsync(db)).FileName);
        second.Response.Dispose();
    }

    // ---- AC8: a closed guard refuses the upload unread and shows no CV metadata ------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("production", true)]
    [InlineData("staging", false)]
    public async Task WithTheGuardClosedTheUploadIs503UnreadAndCvShowsNoMetadata(string railwayEnvironment, bool enabled)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        await using var google = new FakeGoogle();
        var extractor = new RecordingExtractor();
        var railway = new FixedEnvironmentVariables(new Dictionary<string, string> { [PrivateDataGuard.EnvironmentNameVariable] = railwayEnvironment });
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor, railway: railway, privateDataEnabled: enabled);
        await SeedThroughSqlAsync(db, $"{canary}.pdf");
        await SetLanguageAsync(db, "en");

        var before = await RowJsonAsync(db);
        var token = await host.TokenAsync("/digests/latest");

        var upload = await host.UploadAsync("new.pdf", CvFixtures.Pdf("Fictional text."), token: token);
        using var page = await host.Owner.GetAsync("/cv");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, upload.Response.StatusCode);
        Assert.Equal(0, host.BytesRead(upload.Id));
        Assert.Equal(0, extractor.Calls);
        Assert.Equal(before, await RowJsonAsync(db));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
        Assert.Contains("Not shown here.", html, StringComparison.Ordinal);
        Assert.Contains("CV hidden · uploads refused", html, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dt>Type</dt>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dt>Size</dt>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<time", html, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"file\"", html, StringComparison.Ordinal);
        upload.Response.Dispose();
    }

    // ---- AC9: signed out ----------------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SignedOutTheUploadIs401WithoutLocationUnreadAndCvRedirectsToSignIn()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        var extractor = new RecordingExtractor();
        await using var host = await CvHost.StartAsync(db, google, extractor: extractor, signIn: false);
        await SeedThroughSqlAsync(db);

        var before = await RowJsonAsync(db);

        var upload = await host.UploadAsync("new.pdf", CvFixtures.Pdf("Fictional text."), token: null);
        using var page = await host.Owner.GetAsync("/cv");

        Assert.Equal(HttpStatusCode.Unauthorized, upload.Response.StatusCode);
        Assert.Null(upload.Response.Headers.Location);
        Assert.Equal(0, host.BytesRead(upload.Id));
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("/signin?ReturnUrl=%2Fcv", page.Headers.Location?.OriginalString);
        Assert.Equal(0, extractor.Calls);
        Assert.Equal(before, await RowJsonAsync(db));
        upload.Response.Dispose();
    }

    // ---- AC10: no temp files ------------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StoredRefusedAndOversizedUploadsCreateNoTempFile()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var temp = Directory.CreateTempSubdirectory("cv-upload-tmp-");
        var previous = Environment.GetEnvironmentVariable("TMPDIR");
        var created = new ConcurrentQueue<string>();
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", temp.FullName + Path.DirectorySeparatorChar);
            Assert.Equal(Path.GetFullPath(temp.FullName + Path.DirectorySeparatorChar), Path.GetTempPath());
            await using var google = new FakeGoogle();
            await using var host = await CvHost.StartAsync(db, google);
            using var watcher = new FileSystemWatcher(temp.FullName) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            watcher.Created += (_, e) => created.Enqueue(e.Name ?? string.Empty);

            using var stored = await host.UploadAsync("stored.pdf", CvFixtures.Pdf("Fictional stored text"));
            using var refused = await host.UploadAsync("refused.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\nnot a real pdf body"));
            var tooLarge = await host.UploadAsync("large.pdf", PdfShaped(MaxFileBytes + 1), chunked: true);
            await Task.Delay(500);

            Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.Response.StatusCode);
            tooLarge.Response.Dispose();
            Assert.Empty(created);
            Assert.Empty(temp.EnumerateFileSystemInfos("*", SearchOption.AllDirectories));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previous);
            temp.Delete(recursive: true);
        }
    }

    // ---- AC11: a CV canary never reaches telemetry, the console or the logs ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvCanaryInTheFileNameAndTextNeverReachesTelemetryStdoutOrLogs()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        var logs = new CollectingLoggerProvider();
        using var output = new CapturedConsole();
        await using (var host = await CvHost.StartAsync(db, google, otlp: otlp, logs: logs))
        {
            using var stored = await host.UploadAsync($"{canary}.docx", CvFixtures.Docx($"Fictional profile {canary}"));
            using var refused = await host.UploadAsync($"{canary}-broken.docx", CvFixtures.CorruptDocx($"Fictional profile {canary}"));
            Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Equal("malformed", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());

            Assert.True(
                await otlp.WaitUntilAsync(r => UploadServerSpans(r).Count() >= 2),
                "the two POST /profile/cv server spans were not exported");
            host.Factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            host.Factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        Assert.Contains(canary.Value, Assert.Single(await RowsAsync(db)).ExtractedText, StringComparison.Ordinal);
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
        Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(text => text.Contains(canary.Value, StringComparison.Ordinal)));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static IEnumerable<Otlp.DetailedSpan> UploadServerSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces"))
            .Where(s => s.Attributes.TryGetValue("url.path", out var path) && path.Text == "/profile/cv"
                && s.Attributes.TryGetValue("http.request.method", out var method) && method.Text == "POST");

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    /// <summary>The English card's size: 'bytes', whole KB, or MB with a decimal point.</summary>
    private static string EnglishSizeText(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{Math.Max(1, (long)Math.Round(bytes / 1024d))} KB",
        _ => (bytes / (1024d * 1024d)).ToString("0.0", English) + " MB",
    };

    /// <summary>Stores the owner's language ('pl' or 'en') in app_settings, as the header switch would.</summary>
    private static async Task SetLanguageAsync(string db, string language)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO app_settings (id, language, updated_at) VALUES (1, @language, now()) "
            + "ON CONFLICT (id) DO UPDATE SET language = EXCLUDED.language, updated_at = EXCLUDED.updated_at;",
            connection);
        command.Parameters.AddWithValue("language", language);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The page with entities decoded, so Polish letters read as written.</summary>
    private static async Task<(HttpStatusCode Status, string Html)> PageAsync(CvHost host, string path)
    {
        using var response = await host.Owner.GetAsync(path);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    /// <summary>A file of <paramref name="length"/> bytes that starts like a PDF (so only its size or parse can refuse it).</summary>
    private static byte[] PdfShaped(int length)
    {
        var bytes = new byte[length];
        "%PDF-1.7\n"u8.CopyTo(bytes);
        bytes.AsSpan(9).Fill((byte)'x');
        return bytes;
    }

    private sealed record Row(byte[] Content, string FileName, string ExtractedText, string ContentType, long SizeBytes, string Sha256, DateTimeOffset UploadedAt);

    private static async Task<List<Row>> RowsAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at FROM owner_cv ORDER BY id", connection);
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(
                (byte[])reader.GetValue(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5),
                new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero)));
        }

        return rows;
    }

    /// <summary>Every column of every owner_cv row, so any change shows.</summary>
    private static async Task<List<string>> RowJsonAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_jsonb(c)::text FROM owner_cv c ORDER BY id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Stores a CV row straight through SQL (as an earlier upload would have), for tests whose host can't upload.</summary>
    private static async Task SeedThroughSqlAsync(
        string db, string fileName = "seeded.pdf", long sizeBytes = 5, DateTimeOffset? uploadedAt = null, string contentType = "Pdf", string text = "Fictional seeded text.")
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES (1, @content, @name, @text, @type, @size, repeat('a', 64), coalesce(@uploaded, now()));",
            connection);
        command.Parameters.AddWithValue("content", "%PDF-"u8.ToArray());
        command.Parameters.AddWithValue("name", fileName);
        command.Parameters.AddWithValue("text", text);
        command.Parameters.AddWithValue("type", contentType);
        command.Parameters.AddWithValue("size", sizeBytes);
        command.Parameters.Add(new NpgsqlParameter("uploaded", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = uploadedAt is { } at ? at : DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    /// <summary>One upload: its id (for the server-side byte counter) and its response.</summary>
    private sealed record Sent(string Id, HttpResponseMessage Response);

    /// <summary>The extractor, recording each call, then the real one.</summary>
    private sealed class RecordingExtractor : ICvTextExtractor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public int LastLength { get; private set; }

        public CvExtraction Extract(string fileName, byte[] content)
        {
            Interlocked.Increment(ref _calls);
            LastLength = content.Length;
            return new CvTextExtractor().Extract(fileName, content);
        }
    }

    /// <summary>An extractor whose first call blocks until <see cref="Release"/>; later calls use the real one.</summary>
    private sealed class BlockingExtractor(bool blockFirstCallOnly) : ICvTextExtractor, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private int _calls;

        public ManualResetEventSlim Entered { get; } = new();

        public void Release() => _release.Set();

        public CvExtraction Extract(string fileName, byte[] content)
        {
            if (Interlocked.Increment(ref _calls) == 1 || !blockFirstCallOnly)
            {
                Entered.Set();
                _release.Wait(TimeSpan.FromMinutes(2));
            }

            return new CvTextExtractor().Extract(fileName, content);
        }

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
            Entered.Dispose();
        }
    }

    /// <summary>Counts the request body bytes the app reads, per upload id (a test-only header).</summary>
    private sealed class BodyCounter : IStartupFilter
    {
        private readonly ConcurrentDictionary<string, long> _read = new(StringComparer.Ordinal);

        public long this[string id] => _read.TryGetValue(id, out var bytes) ? bytes : 0;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers[UploadIdHeader].ToString() is { Length: > 0 } id)
                {
                    _read.TryAdd(id, 0);
                    context.Request.Body = new CountingStream(context.Request.Body, read => _read.AddOrUpdate(id, read, (_, total) => total + read));
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class CountingStream(Stream inner, Action<int> onRead) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            onRead(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            onRead(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A multipart body with one file part (and optionally a text field of <c>padding</c> bytes before it, or a form
    /// token field), sent with or without a Content-Length.
    /// </summary>
    private sealed class MultipartUpload(string fileName, byte[] content, bool chunked, int padding, string? formToken) : HttpContent
    {
        private const string Boundary = "cv-test-boundary-7d1f";

        public MultipartUpload Init()
        {
            Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={Boundary}");
            return this;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            if (formToken is not null)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"--{Boundary}\r\nContent-Disposition: form-data; name=\"__RequestVerificationToken\"\r\n\r\n{formToken}\r\n"));
            }

            if (padding > 0)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"--{Boundary}\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\n"));
                var chunk = new byte[64 * 1024];
                chunk.AsSpan().Fill((byte)'n');
                for (var left = padding; left > 0; left -= chunk.Length)
                {
                    await stream.WriteAsync(chunk.AsMemory(0, Math.Min(left, chunk.Length)));
                }

                await stream.WriteAsync("\r\n"u8.ToArray());
            }

            await stream.WriteAsync(Head());
            for (var offset = 0; offset < content.Length; offset += 64 * 1024)
            {
                await stream.WriteAsync(content.AsMemory(offset, Math.Min(64 * 1024, content.Length - offset)));
            }

            await stream.WriteAsync(Tail());
        }

        protected override bool TryComputeLength(out long length)
        {
            if (chunked || padding > 0 || formToken is not null)
            {
                length = 0;
                return false;
            }

            length = Head().Length + content.LongLength + Tail().Length;
            return true;
        }

        private byte[] Head() => Encoding.UTF8.GetBytes(
            $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\nContent-Type: application/octet-stream\r\n\r\n");

        private static byte[] Tail() => Encoding.ASCII.GetBytes($"\r\n--{Boundary}--\r\n");
    }

    /// <summary>The API on loopback Kestrel (so Kestrel's own request limit applies), the owner signed in.</summary>
    private sealed class CvHost : IAsyncDisposable
    {
        private readonly BodyCounter _counter;
        private readonly HttpClient _client;

        private CvHost(WebApplicationFactory<Program> factory, BodyCounter counter, HttpClient client)
        {
            Factory = factory;
            _counter = counter;
            _client = client;
            Owner = new TestBrowser(client);
        }

        public WebApplicationFactory<Program> Factory { get; }

        public TestBrowser Owner { get; }

        public static async Task<CvHost> StartAsync(
            string db,
            FakeGoogle google,
            ICvTextExtractor? extractor = null,
            TimeProvider? time = null,
            FixedEnvironmentVariables? railway = null,
            bool privateDataEnabled = true,
            OtlpTestReceiver? otlp = null,
            CollectingLoggerProvider? logs = null,
            bool signIn = true)
        {
            var counter = new BodyCounter();
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:JobRadar", db);
                var settings = privateDataEnabled ? PrivateDataTestSettings.Open() : [];
                settings["ConnectionStrings:JobRadar"] = db;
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
                    services.AddSingleton<IStartupFilter>(counter);
                    services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                    if (extractor is not null)
                    {
                        services.AddSingleton(extractor);
                    }

                    if (time is not null)
                    {
                        services.AddSingleton(time);
                    }
                });
            });
            // UseKestrel(0) leaves Kestrel's default localhost:5000 endpoint, a fixed port shared with any
            // concurrent test run; an explicit 127.0.0.1:0 binds a truly dynamic loopback port.
            factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            factory.StartServer();
            using var probe = factory.CreateClient();
            var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{probe.BaseAddress!.Port}"),
                Timeout = TimeSpan.FromMinutes(2),
            };
            // The app trusts a loopback proxy's X-Forwarded-Proto: the session and antiforgery cookies are Secure-only.
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
            var host = new CvHost(factory, counter, client);
            if (signIn)
            {
                await GoogleSignIn.SignInOwnerAsync(host.Owner, google);
            }

            return host;
        }

        public long BytesRead(string id) => _counter[id];

        /// <summary>The antiforgery token from a page's hidden field.</summary>
        public async Task<string> TokenAsync(string path = "/cv")
        {
            using var response = await Owner.GetAsync(path);
            var page = await response.Content.ReadAsStringAsync();
            var match = AntiforgeryField().Match(page);
            Assert.True(match.Success, $"{path} carries no antiforgery token");
            return WebUtility.HtmlDecode(match.Groups["value"].Value);
        }

        /// <summary>Uploads with a fresh token from GET /cv.</summary>
        public async Task<HttpResponseMessage> UploadAsync(string fileName, byte[] content) =>
            (await UploadAsync(fileName, content, token: await TokenAsync())).Response;

        public async Task<Sent> UploadAsync(string fileName, byte[] content, bool chunked, int padding = 0) =>
            await UploadAsync(fileName, content, await TokenAsync(), chunked: chunked, padding: padding);

        public async Task<Sent> UploadAsync(
            string fileName, byte[] content, string? token, string? formToken = null, bool chunked = false, int padding = 0, bool expectContinue = false)
        {
            var id = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/profile/cv", UriKind.Relative))
            {
                Content = new MultipartUpload(fileName, content, chunked, padding, formToken).Init(),
            };
            request.Headers.ExpectContinue = expectContinue;
            var headers = new Dictionary<string, string> { [UploadIdHeader] = id };
            if (token is not null)
            {
                headers["RequestVerificationToken"] = token;
            }

            return new Sent(id, await Owner.SendAsync(request, headers));
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await Factory.DisposeAsync();
        }
    }
}
