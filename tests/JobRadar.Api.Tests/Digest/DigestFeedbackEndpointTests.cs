using System.Diagnostics;
using System.Globalization;
using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace JobRadar.Api.Tests.Digest;

/// <summary>
/// The API's <c>GET /digest/feedback</c> endpoint against a real migrated Postgres database: owner only (401 signed out,
/// no redirect) and read-only (a valid link answers a page and writes nothing).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class DigestFeedbackEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string HostileTitle = "Dev <Ops> & \"AI\"";
    private const string HostingDiagnostics = "Microsoft.AspNetCore.Hosting.Diagnostics";

    // Synthetic signing material, built at run time from parts; never a real one.
    private static readonly string Signer = string.Concat(Enumerable.Repeat("synthetic-feedback-signing-", 2)) + Guid.NewGuid().ToString("N");
    private static readonly string OtherSigner = string.Concat(Enumerable.Repeat("synthetic-other-signing-", 2)) + Guid.NewGuid().ToString("N");

    // Microsecond-aligned UTC instants, as Postgres stores them.
    private static readonly DateTimeOffset T1 = new(2026, 12, 17, 6, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = T1.AddMinutes(7).AddTicks(1234 * TimeSpan.TicksPerMicrosecond);

    // ---- AC2: signed out, a feedback link answers 401 with no redirect and writes nothing ---------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignedOutFeedbackRequestIs401WithNoLocationAndLeavesDigestFeedbackUnchanged(bool validToken)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await SeedVoteAsync(db, item, "Down", T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        var token = validToken ? DigestLinkToken.Create(Signer, item, DigestVote.Up) : "not-a-valid-token";

        using var response = await browser.GetAsync(FeedbackPath(token));
        using var health = await browser.GetAsync("/health");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Empty(google.Requests);
        Assert.Equal([Row(item, "Down", T1)], await FeedbackRowsAsync(db));
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);
    }

    // ---- AC9: signed in, a valid link answers a read-only page and writes nothing ---------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidThumbsUpLinkAnswersAReadOnlyPageAndInsertsNoRatingForAnUnratedItem()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = DigestLinkToken.Create(Signer, item, DigestVote.Up);

        using var response = await browser.GetAsync(FeedbackPath(token));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Contains("Rating links no longer record ratings.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidThumbsUpLinkForAnItemRatedThumbsDownKeepsTheVoteAndItsTime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await SeedVoteAsync(db, item, "Down", T2);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Equal([Row(item, "Down", T2)], await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidLinkForAnItemThatDoesNotExistStillAnswers200BecauseNothingIsLookedUp()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var existing = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, existing + 1000, DigestVote.Up)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- AC9: tampered or missing tokens are rejected and store nothing -----------------------------------

    public static TheoryData<string> Tamperings => ["flipped", "truncated", "padded", "foreign-key", "missing"];

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Tamperings))]
    public async Task ASignedInTamperedOrMissingTokenIsRejectedWith400AndChangesNoRating(string tampering)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var rated = await SeedItemAsync(db, HostileTitle);
        var unrated = await SeedItemAsync(db, "Synthetic Engineer");
        await SeedVoteAsync(db, rated, "Up", T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var item in new[] { rated, unrated })
        {
            var valid = DigestLinkToken.Create(Signer, item, DigestVote.Down);
            var sent = Tamper(valid, item, tampering);

            using var response = await browser.GetAsync(sent is null ? "/digest/feedback" : FeedbackPath(sent));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
            Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
            Assert.DoesNotContain(valid, body, StringComparison.Ordinal);
            if (sent is not null)
            {
                Assert.DoesNotContain(sent, body, StringComparison.Ordinal);
            }
        }

        Assert.Equal([Row(rated, "Up", T1)], await FeedbackRowsAsync(db));
    }

    // ---- AC9: a blank key gives 503, a short key stops startup -----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithABlankSigningKeyTheApiStartsServesHealthAndAnswersASignedInFeedbackLinkWith503StoringNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, signer: string.Empty);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var health = await browser.GetAsync("/health");
        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Contains("Rating links are not available right now.", body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANonBlankSigningKeyShorterThan32BytesStopsTheApiAtStartupNamingTheSettingButNotTheValue()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var shortKey = Signer[..31];
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, signer: shortKey);

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("Digest:LinkSigningKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(shortKey, error.Message, StringComparison.Ordinal);
    }

    // ---- #63 AC11: the private-data guard is checked on every request ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnOneHostAValidLinkAnswersWhileTheGuardIsOpen503WhileItIsClosedAndAnswersAgainOnceReopened()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await SeedVoteAsync(db, item, "Up", T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        var down = DigestLinkToken.Create(Signer, item, DigestVote.Down);

        using (var open = await browser.GetAsync(FeedbackPath(down)))
        {
            Assert.Equal(HttpStatusCode.OK, open.StatusCode);
            Assert.Contains("Rating links no longer record ratings.", await open.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        configuration[PrivateDataGuard.EnabledSetting] = "false";
        using (var closed = await browser.GetAsync(FeedbackPath(down)))
        {
            var body = await closed.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
            Assert.Equal("text/html; charset=utf-8", closed.Content.Headers.ContentType?.ToString());
            Assert.True(closed.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
            Assert.Contains("Rating links are not available right now.", body, StringComparison.Ordinal);
            Assert.DoesNotContain(down, body, StringComparison.Ordinal);
        }

        configuration[PrivateDataGuard.EnabledSetting] = "true";
        using (var reopened = await browser.GetAsync(FeedbackPath(down)))
        {
            Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        }

        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhileTheGuardIsClosedATamperedLinkAlsoGets503BecauseTheGuardIsCheckedBeforeTheToken()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var tampered = Tamper(DigestLinkToken.Create(Signer, item, DigestVote.Down), item, "flipped") ?? string.Empty;

        using var response = await browser.GetAsync(FeedbackPath(tampered));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Rating links are not available right now.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- no token or key in logs or spans ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LogsScopesAndSpansOfSignedInValidAndTamperedLinksCarryNoTokenAndNoKey()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var google = new FakeGoogle();
        // Provider-specific Trace rules win over provider-agnostic filters; the request URL must stay out anyway.
        await using var factory = CreateFactory(db, google, logs: logs, spans: spans, providerTrace: true);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var up = DigestLinkToken.Create(Signer, item, DigestVote.Up);
        var down = DigestLinkToken.Create(Signer, item, DigestVote.Down);
        var tampered = Tamper(DigestLinkToken.Create(Signer, item, DigestVote.Down), item, "flipped") ?? string.Empty;

        foreach (var (token, status) in new[] { (up, HttpStatusCode.OK), (down, HttpStatusCode.OK), (tampered, HttpStatusCode.BadRequest) })
        {
            using var response = await browser.GetAsync(FeedbackPath(token));
            Assert.Equal(status, response.StatusCode);
        }

        await spans.WaitForAsync(_ => FeedbackServerSpans(spans).Count >= 3);

        Assert.Equal(3, FeedbackServerSpans(spans).Count);
        Assert.Contains(logs.Entries, entry => entry.Scopes?.Any(scope => scope.Contains("/digest/feedback", StringComparison.Ordinal)) == true);
        string[] forbidden = [up, down, tampered, Signer];
        foreach (var text in logs.Entries.SelectMany(e => e.AllText()))
        {
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
        }

        foreach (var span in spans.Spans)
        {
            var texts = span.Activity.TagObjects.Select(t => $"{t.Key}={t.Value}")
                .Append(span.Activity.DisplayName)
                .Concat(span.Activity.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name} {t.Key}={t.Value}")));
            foreach (var text in texts)
            {
                Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
            }
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private static List<CapturedSpan> FeedbackServerSpans(InMemorySpans spans) =>
        spans.Spans.Where(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == "/digest/feedback").ToList();

    private static string FeedbackPath(string token) => $"/digest/feedback?token={token}";

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>The token as sent after <paramref name="tampering"/>; null when no token parameter is sent.</summary>
    private static string? Tamper(string token, long item, string tampering) => tampering switch
    {
        "flipped" => token[..10] + (token[10] == 'A' ? 'B' : 'A') + token[11..],
        "truncated" => token[..^1],
        "padded" => token + "=",
        "foreign-key" => DigestLinkToken.Create(OtherSigner, item, DigestVote.Down),
        "missing" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(tampering)),
    };

    private static string Row(long item, string vote, DateTimeOffset at) =>
        $"{item} {vote} {at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture)}";

    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        string? signer = null,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null,
        bool providerTrace = false,
        FixedEnvironmentVariables? railway = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // A deployed (non-Development) API whose substituted process environment marks Railway staging, with the
            // flag on: the private-data guard is open unless a test closes it.
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings["Digest:LinkSigningKey"] = signer ?? Signer;
            settings["Digest:FeedbackBaseUrl"] = string.Empty;
            if (providerTrace)
            {
                var provider = typeof(CollectingLoggerProvider).FullName;
                settings[$"Logging:{provider}:LogLevel:Default"] = "Trace";
                settings[$"Logging:{provider}:LogLevel:{HostingDiagnostics}"] = "Trace";
                settings[$"Logging:LogLevel:{HostingDiagnostics}"] = "Trace";
            }

            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging =>
            {
                logging.AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace);
                if (providerTrace)
                {
                    logging.AddFilter<CollectingLoggerProvider>(HostingDiagnostics, LogLevel.Trace);
                    logging.AddFilter<CollectingLoggerProvider>(null, LogLevel.Trace);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                spans?.AttachTo(services);
            });
        });

    /// <summary>Seeds a raw offer, its offer titled <paramref name="title"/>, a digest and one item; returns the item id.</summary>
    private static async Task<long> SeedItemAsync(string connectionString, string title, long? id = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var externalId = $"x-{Guid.NewGuid():N}";
        await using var command = new NpgsqlCommand(
            """
            WITH raw AS (
                INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
                VALUES ('fixture', @external, now(), 'Made-up offer for tests.', repeat('a', 64)) RETURNING id),
            offer AS (
                INSERT INTO offers (raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills)
                SELECT id, @title, 'https://example.test/' || @external, '{B2B}', '{}', '{C#}', '{}' FROM raw RETURNING id),
            digest AS (
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('c', 64), 1) RETURNING id)
            INSERT INTO digest_items (id, digest_id, offer_id, position, score)
            SELECT coalesce(@id, nextval(pg_get_serial_sequence('digest_items', 'id'))), digest.id, offer.id, 1, 80 FROM digest, offer RETURNING id;
            """,
            connection);
        command.Parameters.AddWithValue("external", externalId);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = id is { } value ? value : DBNull.Value });
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task SeedVoteAsync(string connectionString, long item, string vote, DateTimeOffset at)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (@item, @vote, @at)", connection);
        command.Parameters.AddWithValue("item", item);
        command.Parameters.AddWithValue("vote", vote);
        command.Parameters.AddWithValue("at", at);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> FeedbackRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT digest_item_id || ' ' || vote || ' ' || to_char(recorded_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US')
              FROM digest_feedback ORDER BY digest_item_id
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
