using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OpenTelemetry.Trace;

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

    // ---- #118 AC1: an up vote sends one user-feedback score attached to the rating request's trace -----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUpVoteSendsOneUserFeedbackScoreWithTheOfferIdAndTheRatingRequestsTraceId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer", priorOffers: 2);
        var offerId = await OfferIdOfItemAsync(db, item);
        // With equal ids the metadata assertion could pass even if the sender sent the item id as offerId.
        Assert.NotEqual(item, offerId);
        var keys = SyntheticLangfuseKeys.Create("rating-up");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        var spans = new InMemorySpans();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), spans: spans, langfuseKeys: keys, langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up"), new("returnUrl", "/digests/latest#o1")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal("/digests/latest#o1", post.Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));

        // The score is posted while the request is still running. Wait for this POST's own finished server span,
        // then flush, so the score is matched to that specific span rather than to any span in the export batch.
        await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == RatingPath(item) && s.Tag("http.response.status_code") == "303");
        var serverTraceId = Assert.Single(spans.Spans, s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == RatingPath(item) && s.Tag("http.response.status_code") == "303").Activity.TraceId.ToString();
        factory.Services.GetRequiredService<TracerProvider>().ForceFlush();

        var score = Assert.Single(langfuse.On("/api/public/scores"));
        Assert.Equal(HttpStatusCode.OK, score.Answered);
        Assert.Equal("POST", score.Method);
        Assert.Equal(keys.Authorization, score.Headers["Authorization"]);
        using var body = JsonDocument.Parse(score.Body);
        var root = body.RootElement;
        Assert.Equal("user-feedback", root.GetProperty("name").GetString());
        Assert.Equal(1, root.GetProperty("value").GetInt32());
        Assert.Equal("NUMERIC", root.GetProperty("dataType").GetString());
        Assert.Equal($"staging-digest-item-{item}", root.GetProperty("id").GetString());
        var metadata = root.GetProperty("metadata");
        Assert.Equal(offerId, metadata.GetProperty("offerId").GetInt64());
        Assert.Single(metadata.EnumerateObject());
        var traceId = root.GetProperty("traceId").GetString() ?? string.Empty;
        Assert.Matches("^[0-9a-f]{32}$", traceId);
        Assert.Equal(serverTraceId, traceId);

        Assert.True(
            await langfuse.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/api/public/otel/v1/traces"))
                .Any(s => s.TraceId == serverTraceId && s.Kind == Otlp.SpanKindServer && s.Attributes.GetValueOrDefault("url.path") == RatingPath(item))),
            "the rating request's own server span was not exported to Langfuse");
    }

    // ---- #118 AC2: changing the vote updates the same score id on the new request's trace --------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingTheVoteToDownUpdatesTheSameScoreIdWithZeroOnTheNewRequestsTrace()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-change");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        var spans = new InMemorySpans();
        var time = new FakeTimeProvider(T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: time, spans: spans, langfuseKeys: keys, langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using (var up = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, up.StatusCode);
        }

        await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == RatingPath(item));
        var firstTraceId = spans.Spans.First(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == RatingPath(item)).Activity.TraceId.ToString();

        time.SetUtcNow(T2);
        using var down = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "down")]);
        Assert.Equal(HttpStatusCode.SeeOther, down.StatusCode);
        await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == RatingPath(item) && s.Activity.TraceId.ToString() != firstTraceId);
        var secondTraceId = spans.Spans.First(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == RatingPath(item) && s.Activity.TraceId.ToString() != firstTraceId).Activity.TraceId.ToString();

        factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
        var scores = langfuse.On("/api/public/scores");
        Assert.Equal(2, scores.Count);
        Assert.All(scores, s => Assert.Equal(HttpStatusCode.OK, s.Answered));
        using var first = JsonDocument.Parse(scores[0].Body);
        using var second = JsonDocument.Parse(scores[1].Body);
        Assert.Equal(first.RootElement.GetProperty("id").GetString(), second.RootElement.GetProperty("id").GetString());
        Assert.Equal($"staging-digest-item-{item}", second.RootElement.GetProperty("id").GetString());
        Assert.Equal(1, first.RootElement.GetProperty("value").GetInt32());
        Assert.Equal(0, second.RootElement.GetProperty("value").GetInt32());
        Assert.Equal(firstTraceId, first.RootElement.GetProperty("traceId").GetString());
        Assert.Equal(secondTraceId, second.RootElement.GetProperty("traceId").GetString());
        Assert.NotEqual(firstTraceId, secondTraceId);
        Assert.Equal([Row(item, "Down", T2)], await FeedbackRowsAsync(db));
        Assert.True(
            await langfuse.WaitUntilAsync(r =>
            {
                var exported = Otlp.Spans(r.Where(x => x.Path == "/api/public/otel/v1/traces")).ToList();
                return exported.Any(s => s.TraceId == firstTraceId && s.Kind == Otlp.SpanKindServer && s.Attributes.GetValueOrDefault("url.path") == RatingPath(item))
                    && exported.Any(s => s.TraceId == secondTraceId && s.Kind == Otlp.SpanKindServer && s.Attributes.GetValueOrDefault("url.path") == RatingPath(item));
            }),
            "both rating requests' server spans were not exported to Langfuse");
    }

    // ---- #118 AC3: no comment, canary, secret or credentials in any score body or log ------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScoreBodiesAndLogsCarryNoCommentCanarySecretOrCredentials()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var (_, item) = await SeedDigestItemAsync(db, $"Synthetic Title {canary}", $"Reason {canary}");
        var keys = SyntheticLangfuseKeys.Create("rating-canary");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, langfuseKeys: keys, langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel");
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

        // The receiver records a score after closing its response, so the redirect can arrive first.
        Assert.True(await langfuse.WaitUntilAsync(requests => requests.Count(r => r.Path == "/api/public/scores") >= 2),
            "Expected two score requests to reach the receiver.");
        var scores = langfuse.On("/api/public/scores");
        Assert.Equal(2, scores.Count);
        Assert.All(scores, s => Assert.Equal(HttpStatusCode.OK, s.Answered));
        string[] forbidden = [canary.Value, keys.SecretValue, keys.EncodedCredentials, keys.Authorization];
        foreach (var score in scores)
        {
            var text = Encoding.UTF8.GetString(score.Body);
            Assert.DoesNotContain("\"comment\"", text, StringComparison.Ordinal);
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
        }

        foreach (var text in logs.Entries.SelectMany(e => e.AllText()))
        {
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
        }
    }

    // ---- #118 AC4: a failing Langfuse still redirects, stores the vote and logs one status/type-only Warning ---

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseAnswering503StillRedirectsAndStoresTheVoteAndLogsOneStatusOnlyWarning()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-503");
        await using var langfuse = new OtlpTestReceiver((_, path, _) => path == "/api/public/scores" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), logs: logs, langfuseKeys: keys, langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", post.Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        var score = Assert.Single(langfuse.On("/api/public/scores"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, score.Answered);
        var warning = Assert.Single(logs.Entries, e => e.Category.EndsWith("LangfuseFeedbackScoreSender", StringComparison.Ordinal) && e.Level == LogLevel.Warning);
        Assert.Contains("503", warning.Message, StringComparison.Ordinal);
        string[] forbidden = [keys.SecretValue, keys.EncodedCredentials, keys.Authorization];
        Assert.All(warning.AllText(), text => Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALangfuseOnAClosedPortStillRedirectsAndStoresTheVoteAndLogsOneTypeOnlyWarning()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-closed");
        var closedPort = OtlpTestReceiver.FreeLoopbackPort();
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), logs: logs, langfuseKeys: keys, langfuseEndpoint: $"http://127.0.0.1:{closedPort}");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", post.Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        var warning = Assert.Single(logs.Entries, e => e.Category.EndsWith("LangfuseFeedbackScoreSender", StringComparison.Ordinal) && e.Level == LogLevel.Warning);
        Assert.Contains("HttpRequestException", warning.Message, StringComparison.Ordinal);
        string[] forbidden = [keys.SecretValue, keys.EncodedCredentials, keys.Authorization];
        Assert.All(warning.AllText(), text => Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal)));
    }

    // ---- #118 AC5: no keys, a running fake, the vote stores and no score goes out -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutLangfuseKeysTheVoteIsStoredAndNoScoreIsSent()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        await using var google = new FakeGoogle();
        // The fake is the configured destination; both keys stay blank (TelemetryTestSettings.Isolated empties them).
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Empty(langfuse.On("/api/public/scores"));
    }

    // ---- #118 AC6: the guard closed (production, or staging not opted in) stores the vote, sends no score ------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("production")]
    [InlineData("staging-disabled")]
    public async Task WhileThePrivateDataGuardIsClosedTheVoteIsStoredAndNoScoreIsSent(string guardCase)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-locked");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        var environment = guardCase == "production" ? FixedEnvironmentVariables.Production() : FixedEnvironmentVariables.Staging();
        // #176 AC8: a fictional CV is stored (written directly: the closed guard refuses the store), yet the rating
        // POST must never read it or queue a version.
        await SeedCvThroughSqlAsync(db, "Fictional locked CV text.");
        var commands = new CapturingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), langfuseKeys: keys, langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel", environment: environment, privateDataEnabled: guardCase != "staging-disabled", interceptor: commands);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");
        var before = commands.Commands.Count;

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Empty(langfuse.On("/api/public/scores"));
        var duringPost = commands.Commands.Skip(before).ToList();
        Assert.Contains(duringPost, c => c.Contains("digest_feedback", StringComparison.Ordinal));
        Assert.DoesNotContain(duringPost, c => c.Contains("owner_cv", StringComparison.Ordinal) || c.Contains("cv_versions", StringComparison.Ordinal));
        Assert.Empty(await CvVersionRowsAsync(db));
    }

    // ---- #118 AC7: an unknown item, an invalid vote or a missing token sends no score -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnknownItemAnInvalidVoteOrAMissingTokenSendsNoScore()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-rejected");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, langfuseKeys: keys, langfuseEndpoint: $"{langfuse.BaseUrl}/api/public/otel");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var unknown = await browser.PostFormAsync(RatingPath(item + 1000), [new("__RequestVerificationToken", token), new("vote", "up")]);
        using var sideways = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "sideways")]);
        using var missing = await browser.PostFormAsync(RatingPath(item), [new("vote", "up")]);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, sideways.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Empty(langfuse.On("/api/public/scores"));
    }

    // ---- #118 AC8: the score uses the direct, loopback-only transport (no off-machine connect, no proxy) -------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScoreNeverConnectsWhenTheLoopbackHostNameResolvesToANonLoopbackAddress()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-resolve-away");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        var away = TestNetwork.NonLoopbackAddress();
        using var offMachine = RecordingTcpProxy.TryListenOn(away, langfuse.Port);
        var resolver = new FixedHostResolver("localhost", away);
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), logs: logs, langfuseKeys: keys, langfuseEndpoint: $"http://localhost:{langfuse.Port}", resolver: resolver);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", post.Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.True(resolver.Lookups > 0, "the score client never asked the resolver where localhost points");
        Assert.Empty(langfuse.On("/api/public/scores"));
        Assert.Equal(0, offMachine?.Connections ?? 0);
        var warning = Assert.Single(logs.Entries, e => e.Category.EndsWith("LangfuseFeedbackScoreSender", StringComparison.Ordinal) && e.Level == LogLevel.Warning);
        string[] forbidden = [keys.SecretValue, keys.EncodedCredentials, keys.Authorization];
        Assert.All(warning.AllText(), text => Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScoreOnLoopbackBypassesAConfiguredProxyAndReachesTheFakeDirectly()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var keys = SyntheticLangfuseKeys.Create("rating-proxy");
        await using var langfuse = new OtlpTestReceiver(ScoreContractResponder);
        using var proxy = new RecordingTcpProxy();
        var previousProxy = HttpClient.DefaultProxy;
        // Only requests to the Langfuse receiver are sent to the proxy, so other traffic in the process is unaffected.
        HttpClient.DefaultProxy = new OnlyPortProxy(proxy.Address, langfuse.Port);
        try
        {
            await using var google = new FakeGoogle();
            await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1), langfuseKeys: keys, langfuseEndpoint: langfuse.BaseUrl);
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await PageTokenAsync(browser, "/digests/latest");

            using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

            Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
            Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
            var score = Assert.Single(langfuse.On("/api/public/scores"));
            Assert.Equal(HttpStatusCode.OK, score.Answered);
        }
        finally
        {
            HttpClient.DefaultProxy = previousProxy;
        }

        Assert.Equal(0, proxy.Connections);
    }

    // ---- #176: an accepted 👍 queues one CV version per offer and CV upload --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFirstThumbsUpWithAStoredCvQueuesOneGeneratingVersionWithTheCvsExactTextAndRedirectsAsUsual()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer", priorOffers: 2);
        var offer = await OfferIdOfItemAsync(db, item);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1));
        var upload = await SaveCvAsync(factory, "Fictional CV text A.\nLine two.");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up"), new("returnUrl", "/digests/latest#o1")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal("/digests/latest#o1", post.Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Equal([VersionRow(offer, upload, "Generating", "Fictional CV text A.\nLine two.", T1)], await CvVersionRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepeatedThumbsUpOnTheSameItemAndOnAnotherDigestsItemForTheSameOfferLeaveOneUnchangedVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var offer = await OfferIdOfItemAsync(db, item);
        var (_, otherItem) = await SeedAnotherDigestItemForOfferAsync(db, offer);
        var time = new FakeTimeProvider(T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: time);
        var upload = await SaveCvAsync(factory, "Fictional CV text A.");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");
        using (var first = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, first.StatusCode);
        }

        var queued = await CvVersionRowsAsync(db);

        time.SetUtcNow(T2);
        using var again = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);
        using var otherDigest = await browser.PostFormAsync(RatingPath(otherItem), [new("__RequestVerificationToken", token), new("vote", "up")]);
        var concurrent = await Task.WhenAll(
            browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]),
            browser.PostFormAsync(RatingPath(otherItem), [new("__RequestVerificationToken", token), new("vote", "up")]));

        Assert.Equal(HttpStatusCode.SeeOther, again.StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, otherDigest.StatusCode);
        Assert.All(concurrent, r => Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode));
        Assert.Equal([Row(item, "Up", T1), Row(otherItem, "Up", T2)], await FeedbackRowsAsync(db));
        Assert.Equal([VersionRow(offer, upload, "Generating", "Fictional CV text A.", T1)], queued);
        Assert.Equal(queued, await CvVersionRowsAsync(db));
        foreach (var response in concurrent)
        {
            response.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoConcurrentFirstThumbsUpOnTwoDigestsItemsForOneOfferQueueExactlyOneVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var offer = await OfferIdOfItemAsync(db, item);
        var (otherDigest, otherItem) = await SeedAnotherDigestItemForOfferAsync(db, offer);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1));
        var upload = await SaveCvAsync(factory, "Fictional CV text A.");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        var responses = await Task.WhenAll(
            browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]),
            browser.PostFormAsync(RatingPath(otherItem), [new("__RequestVerificationToken", token), new("vote", "up")]));

        Assert.Equal(HttpStatusCode.SeeOther, responses[0].StatusCode);
        Assert.Equal($"/digests/{digest}#o1", responses[0].Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.SeeOther, responses[1].StatusCode);
        Assert.Equal($"/digests/{otherDigest}#o1", responses[1].Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1), Row(otherItem, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Equal([VersionRow(offer, upload, "Generating", "Fictional CV text A.", T1)], await CvVersionRowsAsync(db));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ThumbsDownThenThumbsUpAgainNeitherRemovesNorAddsAVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var offer = await OfferIdOfItemAsync(db, item);
        var time = new FakeTimeProvider(T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: time);
        var upload = await SaveCvAsync(factory, "Fictional CV text A.");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");
        using (var up = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, up.StatusCode);
        }

        time.SetUtcNow(T2);
        using var down = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "down")]);
        var afterDown = await CvVersionRowsAsync(db);
        time.SetUtcNow(T2.AddHours(1));
        using var upAgain = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, down.StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, upAgain.StatusCode);
        Assert.Equal([VersionRow(offer, upload, "Generating", "Fictional CV text A.", T1)], afterDown);
        Assert.Equal(afterDown, await CvVersionRowsAsync(db));
        Assert.Equal([Row(item, "Up", T2.AddHours(1))], await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnchangedThumbsUpAfterANewCvUploadQueuesAVersionForTheNewUploadAndKeepsTheOldOne()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var offer = await OfferIdOfItemAsync(db, item);
        var time = new FakeTimeProvider(T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: time);
        var uploadA = await SaveCvAsync(factory, "Fictional CV text A.");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");
        using (var up = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, up.StatusCode);
        }

        var uploadB = await SaveCvAsync(factory, "Fictional CV text B.");
        time.SetUtcNow(T2);

        using var upAgain = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, upAgain.StatusCode);
        Assert.NotEqual(uploadA, uploadB);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Equal(
            new[]
            {
                VersionRow(offer, uploadA, "Generating", "Fictional CV text A.", T1),
                VersionRow(offer, uploadB, "Generating", "Fictional CV text B.", T2),
            }.Order(StringComparer.Ordinal),
            await CvVersionRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReplacingTheCvAfterAVersionIsQueuedLeavesTheQueuedSnapshotOnTheOldText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        var offer = await OfferIdOfItemAsync(db, item);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1));
        var uploadA = await SaveCvAsync(factory, "Fictional CV text A.");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");
        using (var up = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]))
        {
            Assert.Equal(HttpStatusCode.SeeOther, up.StatusCode);
        }

        await SaveCvAsync(factory, "Fictional CV text B.");

        Assert.Equal([VersionRow(offer, uploadA, "Generating", "Fictional CV text A.", T1)], await CvVersionRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AThumbsUpWithoutAStoredCvStoresTheVoteRedirectsAndQueuesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (digest, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, time: new FakeTimeProvider(T1));
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var post = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", post.Headers.Location?.OriginalString);
        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
        Assert.Empty(await CvVersionRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnknownItemAnInvalidVoteOrASignedOutPostQueuesNoVersionWithACvStored()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (_, item) = await SeedDigestItemAsync(db, "Synthetic Rating Engineer");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        await SaveCvAsync(factory, "Fictional CV text A.");
        var signedOut = new TestBrowser(CreateClient(factory));
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PageTokenAsync(browser, "/digests/latest");

        using var unknown = await browser.PostFormAsync(RatingPath(item + 1000), [new("__RequestVerificationToken", token), new("vote", "up")]);
        using var sideways = await browser.PostFormAsync(RatingPath(item), [new("__RequestVerificationToken", token), new("vote", "sideways")]);
        using var anonymous = await signedOut.PostFormAsync(RatingPath(item), [new("vote", "up")]);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, sideways.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Empty(await FeedbackRowsAsync(db));
        Assert.Empty(await CvVersionRowsAsync(db));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static string RatingPath(long item) => $"/digests/items/{item}/rating";

    /// <summary>The offer id of a seeded digest item, the only value the score's metadata carries.</summary>
    private static async Task<long> OfferIdOfItemAsync(string connectionString, long item)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT offer_id FROM digest_items WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", item);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>Answers 200 for trace exports and contract-holding scores; 400 for a score body that breaks the contract.</summary>
    private static HttpStatusCode ScoreContractResponder(string method, string path, byte[] body) =>
        path == "/api/public/scores" && !IsContractScore(method, body) ? HttpStatusCode.BadRequest : HttpStatusCode.OK;

    private static bool IsContractScore(string method, byte[] body)
    {
        if (method != "POST")
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !IsNonEmptyString(root, "id")
                || !IsNonEmptyString(root, "name"))
            {
                return false;
            }

            if (!root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number is not (0 or 1))
            {
                return false;
            }

            if (!root.TryGetProperty("dataType", out var dataType) || dataType.ValueKind != JsonValueKind.String || dataType.GetString() != "NUMERIC")
            {
                return false;
            }

            if (!root.TryGetProperty("traceId", out var traceId) || traceId.ValueKind != JsonValueKind.String || !Regex.IsMatch(traceId.GetString() ?? string.Empty, "^[0-9a-f]{32}$"))
            {
                return false;
            }

            if (root.TryGetProperty("comment", out _))
            {
                return false;
            }

            if (!root.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return metadata.EnumerateObject().Select(p => p.Name).ToList() is ["offerId"];
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsNonEmptyString(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString());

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
        string? principalEmail = null,
        SyntheticLangfuseKeys? langfuseKeys = null,
        string? langfuseEndpoint = null,
        IEnvironmentVariableReader? environment = null,
        bool privateDataEnabled = true,
        TelemetryHostResolver? resolver = null,
        CapturingCommandInterceptor? interceptor = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = privateDataEnabled
                ? PrivateDataTestSettings.Open()
                : new Dictionary<string, string?> { [PrivateDataTestSettings.Enabled] = "false" };
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings["Digest:LinkSigningKey"] = Signer;
            if (langfuseEndpoint is not null)
            {
                settings["Telemetry:Langfuse:Endpoint"] = langfuseEndpoint;
            }

            if (langfuseKeys is not null)
            {
                settings["Telemetry:Langfuse:PublicKey"] = langfuseKeys.PublicValue;
                settings["Telemetry:Langfuse:SecretKey"] = langfuseKeys.SecretValue;
            }

            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(environment ?? FixedEnvironmentVariables.Staging());
                if (time is not null)
                {
                    services.AddSingleton<TimeProvider>(time);
                }

                spans?.AttachTo(services);
                if (resolver is not null)
                {
                    services.AddSingleton(resolver);
                }

                if (interceptor is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(interceptor));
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

    /// <summary>
    /// Seeds an offer and a digest with one snapshot item at position 1; returns the digest id and the item id.
    /// <paramref name="priorOffers"/> extra offers go in first, so the rated item's offer id differs from its item id.
    /// </summary>
    private static async Task<(long Digest, long Item)> SeedDigestItemAsync(string connectionString, string title, string reason = "Synthetic reason.", int priorOffers = 0)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var externalId = $"x-{Guid.NewGuid():N}";
        if (priorOffers > 0)
        {
            await using var prior = new NpgsqlCommand(
                """
                WITH raw AS (
                    INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
                    SELECT 'fixture', 'x-prior-' || g || '-' || @external, now(), 'Made-up offer for tests.', repeat('a', 64)
                      FROM generate_series(1, @priorOffers) AS g RETURNING id)
                INSERT INTO offers (raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills)
                SELECT id, 'Synthetic prior offer', 'https://example.test/prior/' || id, '{B2B}', '{}', '{C#}', '{}' FROM raw;
                """,
                connection);
            prior.Parameters.AddWithValue("external", externalId);
            prior.Parameters.AddWithValue("priorOffers", priorOffers);
            await prior.ExecuteNonQueryAsync();
        }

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

    /// <summary>Stores <paramref name="text"/> as the owner's CV through the app's own store (as POST /cv does); returns its upload id.</summary>
    private static async Task<Guid> SaveCvAsync(WebApplicationFactory<Program> factory, string text)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
        var guard = scope.ServiceProvider.GetRequiredService<PrivateDataGuard>();
        await OwnerCvStore.SaveAsync(context, guard, CvFixtures.Docx(text), "fictional-cv.docx", CvContentType.Docx, text, T1, CancellationToken.None);
        return await context.OwnerCvs.AsNoTracking().Select(c => c.UploadId).SingleAsync();
    }

    /// <summary>Writes a fictional CV straight into owner_cv, for a host whose closed guard refuses the store.</summary>
    private static async Task SeedCvThroughSqlAsync(string connectionString, string text)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES (1, '\\x255044462d', 'fictional.pdf', @text, 'Pdf', 5, repeat('f', 64), now());",
            connection);
        command.Parameters.AddWithValue("text", text);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A second digest listing <paramref name="offerId"/> at position 1; returns the digest id and the item id.</summary>
    private static async Task<(long Digest, long Item)> SeedAnotherDigestItemForOfferAsync(string connectionString, long offerId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            WITH digest AS (
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('d', 64), 1) RETURNING id)
            INSERT INTO digest_items (digest_id, offer_id, position, score, title, company, url, salary_ranges, reason, gaps)
            SELECT digest.id, @offer, 1, 75, 'Synthetic Rating Engineer', 'Acme Synthetic', 'https://example.test/again', '[]', 'Synthetic reason.', '{}'
              FROM digest RETURNING digest_id, id;
            """,
            connection);
        command.Parameters.AddWithValue("offer", offerId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static string VersionRow(long offer, Guid upload, string status, string sourceText, DateTimeOffset queuedAt) =>
        JsonSerializer.Serialize(new[] { offer.ToString(CultureInfo.InvariantCulture), upload.ToString(), status, sourceText, queuedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture), "0", "null", "null", "null" });

    /// <summary>Every cv_versions row, every column, ordered by its JSON text.</summary>
    private static async Task<List<string>> CvVersionRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT offer_id, upload_id, status, coalesce(source_text, 'null'),
                   to_char(queued_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US'), attempts,
                   coalesce(result_text, 'null'), coalesce(evidence::text, 'null'), coalesce(failure_reason, 'null')
              FROM cv_versions
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(JsonSerializer.Serialize(new[]
            {
                reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), reader.GetGuid(1).ToString(), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5).ToString(CultureInfo.InvariantCulture), reader.GetString(6), reader.GetString(7), reader.GetString(8),
            }));
        }

        return [.. rows.Order(StringComparer.Ordinal)];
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
