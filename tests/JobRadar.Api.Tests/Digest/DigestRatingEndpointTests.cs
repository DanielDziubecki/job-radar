using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace JobRadar.Api.Tests.Digest;

/// <summary>
/// The in-app 👍/👎 rating: the buttons on the digest pages and <c>POST /digests/items/{id}/rating</c>, against a real
/// migrated Postgres database through the app's real routes, sign-in and antiforgery.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class DigestRatingEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    // Microsecond-aligned UTC instants, as Postgres stores them.
    private static readonly DateTimeOffset T1 = new(2026, 12, 18, 6, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = T1.AddMinutes(9).AddTicks(4321 * TimeSpan.TicksPerMicrosecond);

    // Synthetic signing material, built at run time from parts; never a real one.
    private static readonly string Signer = string.Concat(Enumerable.Repeat("synthetic-rating-signing-", 2)) + Guid.NewGuid().ToString("N");

    // ---- AC1: an unrated item shows both buttons in a rating form, neither current ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnratedItemOnLatestAndDetailsShowsBothVoteButtonsInARatingFormWithAntiforgeryAndNoneMarkedCurrent()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var path in new[] { "/digests/latest", $"/digests/{digest}" })
        {
            using var response = await browser.GetAsync(path);
            var page = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var form = RatingForm(page, item);
            Assert.Matches("<button[^>]*type=\"submit\"[^>]*name=\"vote\" value=\"up\"", form);
            Assert.Matches("<button[^>]*type=\"submit\"[^>]*name=\"vote\" value=\"down\"", form);
            Assert.Equal(2, Regex.Count(form, "<button"));
            Assert.Single(AntiforgeryField().Matches(form));
            Assert.DoesNotContain("aria-pressed=\"true\"", form, StringComparison.Ordinal);
        }
    }

    // ---- AC2 and AC3: clicking stores one row, the other button changes it, the page shows it ---------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClickingThumbsUpStoresOneRowRedirectsAndTheReloadedPageMarksThumbsUpCurrent()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var time = new FakeTimeProvider(T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: time);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up"), new("returnUrl", "/digests/latest#o1")]);
        using var reload = await browser.GetAsync("/digests/latest");
        var form = RatingForm(await reload.Content.ReadAsStringAsync(), item);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal("/digests/latest#o1", post.Headers.Location?.OriginalString);
        Assert.Equal("no-store", post.Headers.CacheControl?.ToString());
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Equal("up", PressedVote(form));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutALocalReturnUrlTheRatingRedirectsToTheItemsDigestAtItsPosition()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "UP"), new("returnUrl", "https://evil.example.test/")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", post.Headers.Location?.OriginalString);
        Assert.Single(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClickingThumbsDownAfterThumbsUpReplacesTheVoteAndItsTimeAndRepeatingItChangesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var time = new FakeTimeProvider(T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: time);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var detailsPath = $"/digests/{digest}";
        var token = await PageTokenAsync(browser, detailsPath);
        using (var up = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, up.StatusCode);
        }

        time.SetUtcNow(T2);
        using var down = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "down")]);
        using var afterDown = await browser.GetAsync(detailsPath);
        var rowsAfterDown = await FeedbackRowsAsync(db);

        time.SetUtcNow(T2.AddHours(1));
        using var again = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "down")]);

        Assert.Equal(HttpStatusCode.SeeOther, down.StatusCode);
        Assert.Equal([Row(item, "Down", T2)], rowsAfterDown);
        Assert.Equal("down", PressedVote(RatingForm(await afterDown.Content.ReadAsStringAsync(), item)));
        Assert.Equal(HttpStatusCode.SeeOther, again.StatusCode);
        Assert.Equal([Row(item, "Down", T2)], await FeedbackRowsAsync(db));
    }

    // ---- AC5: signed out is 401 without Location; a non-owner is denied; nothing written ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedOutRatingPostIs401WithNoLocationAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.PostFormAsync(RatingPath(item), [new("vote", "up")]);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(google.Requests);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANonOwnerRatingPostIsSentToDeniedAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, principalEmail: "stranger@example.test");
        var browser = new TestBrowser(CreateClient(factory));

        using var response = await browser.PostFormAsync(RatingPath(item), [new("vote", "up")]);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/denied", response.Headers.Location?.OriginalString);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- AC6: a missing or wrong antiforgery token is 400 -----------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOwnerRatingPostWithoutOrWithAWrongAntiforgeryTokenIs400AndWritesNothing(bool wrongToken)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");
        List<KeyValuePair<string, string>> fields = [new("vote", "up")];
        if (wrongToken)
        {
            fields.Add(new("__RequestVerificationToken", token[..^4] + (token[^4] == 'A' ? "BBBB" : "AAAA")));
        }

        using var response = await browser.PostFormAsync(RatingPath(item), fields);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- AC7: an unknown item is 404, an invalid vote 400 -----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnknownItemIs404AndAVoteOtherThanUpOrDownIs400AndNeitherWrites()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var unknown = await browser.PostFormAsync(RatingPath(item + 1000), [new("__RequestVerificationToken", token), new("vote", "up")]);
        using var sideways = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "sideways")]);
        using var missing = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token)]);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, sideways.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- AC11: one log event per rating with only the id and the vote ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachRatingPostLogsOneInformationEventWithOnlyTheItemIdAndTheVoteAndNoTitleReasonTokenOrKey()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var title = $"Synthetic Title {canary}";
        var reason = $"Reason {canary}";
        var (_, item) = await SeedDigestItemAsync(db, title, reason);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, spans: spans);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using (var up = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, up.StatusCode);
        }

        using (var down = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "down")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, down.StatusCode);
        }

        await spans.WaitForAsync(s => s.Tag("url.path") == RatingPath(item) && s.Tag("http.response.status_code") == "303");

        var events = logs.Entries.Where(e => e.Category.EndsWith("RatingEndpoint", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.Equal(
            [$"{item} Up", $"{item} Down"],
            events.Select(e => $"{Value(e, "DigestItemId")} {Value(e, "Vote")}"));
        Assert.All(events, e => Assert.Equal(["DigestItemId", "Vote", "{OriginalFormat}"], e.State.Select(p => p.Key).Order(StringComparer.Ordinal)));
        string[] forbidden = [canary.Value, token, Signer];
        foreach (var text in logs.Entries.SelectMany(e => e.AllText()))
        {
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
        }

        foreach (var span in spans.Spans)
        {
            foreach (var text in span.Activity.TagObjects.Select(t => $"{t.Key}={t.Value}").Append(span.Activity.DisplayName))
            {
                Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
            }
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static string RatingPath(long item) => $"/digests/items/{item}/rating";

    private static string? Value(CapturedLogEntry entry, string key) =>
        Convert.ToString(entry.State.Single(p => p.Key == key).Value, CultureInfo.InvariantCulture);

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<button[^>]*value=\"(?<vote>up|down)\"[^>]*aria-pressed=\"true\"")]
    private static partial Regex PressedButton();

    /// <summary>The rating form of <paramref name="item"/> on <paramref name="page"/>; fails when there is not exactly one.</summary>
    private static string RatingForm(string page, long item)
    {
        var matches = Regex.Matches(page, $"<form class=\"rate\" method=\"post\" action=\"/digests/items/{item}/rating\".*?</form>", RegexOptions.Singleline);
        return Assert.Single(matches).Value;
    }

    private static string? PressedVote(string form) =>
        PressedButton().Matches(form) is { Count: 1 } matches ? matches[0].Groups["vote"].Value : null;

    private static async Task<string> PageTokenAsync(TestBrowser browser, string path)
    {
        using var response = await browser.GetAsync(path);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(AntiforgeryField().Match(page).Groups["value"].Value);
    }

    private static string Row(long item, string vote, DateTimeOffset at) =>
        $"{item} {vote} {at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture)}";

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>The API as deployed on staging with the guard open; <paramref name="principalEmail"/> signs every request in as that non-owner.</summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        FakeTimeProvider? time = null,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null,
        string? principalEmail = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings["Digest:LinkSigningKey"] = Signer;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
                if (time is not null)
                {
                    services.AddSingleton<TimeProvider>(time);
                }

                spans?.AttachTo(services);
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

    /// <summary>Seeds an offer and a digest with one snapshot item at position 1; returns the digest id and the item id.</summary>
    private static async Task<(long Digest, long Item)> SeedDigestItemAsync(string connectionString, string title, string reason = "Synthetic reason.")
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
            INSERT INTO digest_items (digest_id, offer_id, position, score, title, company, url, salary_ranges, reason, gaps)
            SELECT digest.id, offer.id, 1, 80, @title, 'Acme Synthetic', 'https://example.test/' || @external, '[]', @reason, '{}'
              FROM digest, offer RETURNING digest_id, id;
            """,
            connection);
        command.Parameters.AddWithValue("external", externalId);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("reason", reason);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1));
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
