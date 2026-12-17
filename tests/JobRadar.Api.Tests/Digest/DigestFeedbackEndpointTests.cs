using System.Diagnostics;
using System.Globalization;
using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace JobRadar.Api.Tests.Digest;

/// <summary>The API's <c>GET /digest/feedback</c> endpoint against a real migrated Postgres database.</summary>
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

    // ---- AC1: a 👍 click stores the rating for the right offer -------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AThumbsUpLinkStoresAnUpRatingForItsItemAndAnswersWithAnEncodedConfirmationPage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var factory = CreateFactory(db, new SettableTime(T1));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, item, DigestVote.Up)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Contains("👍", body, StringComparison.Ordinal);
        Assert.DoesNotContain("👎", body, StringComparison.Ordinal);
        Assert.Contains("Dev &lt;Ops&gt; &amp; &quot;AI&quot;", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<Ops>", body, StringComparison.Ordinal);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
    }

    // ---- AC2: a later 👎 click replaces the rating ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AThumbsDownClickAfterAThumbsUpReplacesTheRatingAndItsTime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        var time = new SettableTime(T1);
        await using var factory = CreateFactory(db, time);
        using var client = factory.CreateClient();
        using (var up = await client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, item, DigestVote.Up))))
        {
            Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        }

        time.Now = T2;

        using var response = await client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, item, DigestVote.Down)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("👎", body, StringComparison.Ordinal);
        Assert.DoesNotContain("👍", body, StringComparison.Ordinal);
        Assert.Equal([Row(item, "Down", T2)], await FeedbackRowsAsync(db));
    }

    // ---- AC3: repeated clicks are idempotent, also when concurrent ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepeatingTheSameVoteInSequenceAndConcurrentlyKeepsOneRowWithTheFirstTime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        var time = new SettableTime(T1);
        await using var factory = CreateFactory(db, time);
        using var client = factory.CreateClient();
        var token = DigestLinkToken.Create(Signer, item, DigestVote.Up);
        using (var first = await client.GetAsync(FeedbackUri(token)))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        time.Now = T2;

        foreach (var repeat in new[] { token, DigestLinkToken.Create(Signer, item, DigestVote.Up), token })
        {
            using var response = await client.GetAsync(FeedbackUri(repeat));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var batch = Enumerable.Range(0, 12)
            .Select(i => i % 2 == 0 ? token : DigestLinkToken.Create(Signer, item, DigestVote.Up))
            .Select(t => client.GetAsync(FeedbackUri(t)))
            .ToList();
        var responses = await Task.WhenAll(batch);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (var response in responses)
        {
            response.Dispose();
        }

        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AConcurrentBatchOfFirstVotesForAnUnratedItemAllSucceedAndStoreExactlyOneRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var factory = CreateFactory(db, new SettableTime(T1));
        using var client = factory.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, item, DigestVote.Up)))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (var response in responses)
        {
            response.Dispose();
        }

        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
    }

    // ---- AC4: tampered or missing tokens are rejected and store nothing -------------------------------

    public static TheoryData<string> Tamperings => ["flipped", "truncated", "padded", "foreign-key", "missing"];

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Tamperings))]
    public async Task ATamperedOrMissingTokenIsRejectedWith400AndChangesNoRating(string tampering)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var rated = await SeedItemAsync(db, HostileTitle);
        var unrated = await SeedItemAsync(db, "Synthetic Engineer");
        var time = new SettableTime(T1);
        await using var factory = CreateFactory(db, time);
        using var client = factory.CreateClient();
        using (var up = await client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, rated, DigestVote.Up))))
        {
            Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        }

        time.Now = T2;

        foreach (var item in new[] { rated, unrated })
        {
            var valid = DigestLinkToken.Create(Signer, item, DigestVote.Down);
            var sent = Tamper(valid, item, tampering);

            using var response = await client.GetAsync(sent is null
                ? new Uri("/digest/feedback", UriKind.Relative)
                : FeedbackUri(sent));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(valid, body, StringComparison.Ordinal);
            if (sent is not null)
            {
                Assert.DoesNotContain(sent, body, StringComparison.Ordinal);
            }
        }

        Assert.Equal([Row(rated, "Up", T1)], await FeedbackRowsAsync(db));
    }

    // ---- AC5: a validly signed token for an unknown item --------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AValidlySignedTokenForADigestItemThatDoesNotExistGets404AndStoresNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var existing = await SeedItemAsync(db, HostileTitle);
        await using var factory = CreateFactory(db, new SettableTime(T1));
        using var client = factory.CreateClient();
        var token = DigestLinkToken.Create(Signer, existing + 1000, DigestVote.Up);

        using var response = await client.GetAsync(FeedbackUri(token));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AVoteForAnItemWhoseDigestIsDeletedWhileTheVoteIsRecordedGets404AndStoresNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var factory = CreateFactory(db, new SettableTime(T1));
        using var client = factory.CreateClient();
        await using var deleter = new NpgsqlConnection(db);
        await deleter.OpenAsync();
        await using var deletion = await deleter.BeginTransactionAsync();
        await using (var delete = new NpgsqlCommand(
            "DELETE FROM digests WHERE id = (SELECT digest_id FROM digest_items WHERE id = @item)", deleter, deletion))
        {
            delete.Parameters.AddWithValue("item", item);
            Assert.Equal(1, await delete.ExecuteNonQueryAsync());
        }

        // The vote arrives while the deletion is in flight, and waits on the deleted item's row lock.
        var vote = client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, item, DigestVote.Up)));
        await WaitUntilAnotherSessionWaitsOnALockAsync(db, vote);
        await deletion.CommitAsync();
        using var response = await vote;
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- AC6: the API needs no profile; a blank key gives 503, a short key stops startup -------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithABlankSigningKeyTheApiStartsServesHealthAndAnswersFeedbackWith503StoringNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var factory = CreateFactory(db, new SettableTime(T1), signer: string.Empty);
        using var client = factory.CreateClient();

        using var health = await client.GetAsync(new Uri("/health", UriKind.Relative));
        using var response = await client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, item, DigestVote.Up)));

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithABlankSigningKeyAndNoDatabaseConfiguredFeedbackStillAnswers503WithAnHtmlPage()
    {
        await using var factory = CreateFactory(string.Empty, new SettableTime(T1), signer: string.Empty);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(FeedbackUri(DigestLinkToken.Create(Signer, 1, DigestVote.Up)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Contains("Feedback is not available", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANonBlankSigningKeyShorterThan32BytesStopsTheApiAtStartupNamingTheSettingButNotTheValue()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var shortKey = Signer[..31];
        await using var factory = CreateFactory(db, new SettableTime(T1), signer: shortKey);

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("Digest:LinkSigningKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(shortKey, error.Message, StringComparison.Ordinal);
    }

    // ---- AC7: no token, key or (item, vote) pair in logs or spans ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LogsScopesAndSpansOfValidUpAndDownVotesAndATamperedRequestCarryNoTokenNoKeyAndNoItemVotePair()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // A distinctive id, so finding it in a log entry means the entry names this item.
        var item = await SeedItemAsync(db, HostileTitle, id: 987_654_321 + Random.Shared.Next(1000));
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        // Provider-specific Trace rules win over provider-agnostic filters; the request URL must stay out anyway.
        await using var factory = CreateFactory(db, new SettableTime(T1), logs: logs, spans: spans, providerTrace: true);
        using var client = factory.CreateClient();
        var up = DigestLinkToken.Create(Signer, item, DigestVote.Up);
        var down = DigestLinkToken.Create(Signer, item, DigestVote.Down);
        var tampered = Tamper(DigestLinkToken.Create(Signer, item, DigestVote.Down), item, "flipped") ?? string.Empty;

        using (var upResponse = await client.GetAsync(FeedbackUri(up)))
        {
            Assert.Equal(HttpStatusCode.OK, upResponse.StatusCode);
        }

        using (var downResponse = await client.GetAsync(FeedbackUri(down)))
        {
            Assert.Equal(HttpStatusCode.OK, downResponse.StatusCode);
        }

        using (var bad = await client.GetAsync(FeedbackUri(tampered)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        await spans.WaitForAsync(_ => FeedbackServerSpans(spans).Count >= 3);

        Assert.Equal(3, FeedbackServerSpans(spans).Count);
        Assert.NotEmpty(logs.Entries);
        // The request scope reaches the collector, so a token or vote put into a scope would be seen below.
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

        var id = item.ToString(CultureInfo.InvariantCulture);
        string[] votes = [nameof(DigestVote.Up), nameof(DigestVote.Down), "👍", "👎"];
        Assert.DoesNotContain(logs.Entries, entry =>
        {
            var all = string.Join("\n", entry.AllText());
            return all.Contains(id, StringComparison.Ordinal)
                && votes.Any(vote => all.Contains(vote, StringComparison.Ordinal));
        });
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private static List<CapturedSpan> FeedbackServerSpans(InMemorySpans spans) =>
        spans.Spans.Where(s => s.Activity.Kind == ActivityKind.Server && s.Tag("http.route") == "/digest/feedback").ToList();

    private static Uri FeedbackUri(string token) => new($"/digest/feedback?token={token}", UriKind.Relative);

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
        TimeProvider time,
        string? signer = null,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null,
        bool providerTrace = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:JobRadar"] = connectionString,
                ["Digest:LinkSigningKey"] = signer ?? Signer,
                ["Digest:FeedbackBaseUrl"] = string.Empty,
            };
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
                services.AddSingleton(time);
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

    private static async Task WaitUntilAnotherSessionWaitsOnALockAsync(string connectionString, Task request)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && !request.IsCompleted)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                connection);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0)
            {
                return;
            }

            await Task.Delay(20);
        }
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

    /// <summary>A clock the test sets; every reading returns <see cref="Now"/>.</summary>
    private sealed class SettableTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
