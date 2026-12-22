using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cost;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using JobRadar.Worker.Cv;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Cv;

/// <summary>
/// The tailoring queue consumer in the real worker host: migrated PostgreSQL, the real guard, approval and keyed
/// OpenRouter tailoring client over a recording HTTP transport, and a fake clock.
/// </summary>
[Collection(HostTestsGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CvTailoringHostedServiceTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string TailoringModel = "synthetic/tailor-pinned";
    private const string Line1 = "- Maintained a task scheduler.";
    private const string Line2 = "- Co-led a Kubernetes migration.";
    private static readonly DateTimeOffset Start = new(2027, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly List<IHost> _hosts = [];

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            host.Dispose();
        }
    }

    [Fact]
    public async Task AQueuedVersionBecomesReadyWithVerifiedLinesAndEvidenceWhenTheStartedWorkerPollsBetweenDigestRuns()
    {
        var run = await ArrangeAsync();
        var key = await QueueAsync(run, Cv("first"));
        run.Http.Respond = _ => Selection(("b3", Line2), ("b2", Line1));

        await run.Host.StartAsync();
        await WaitForAsync(async () => (await ReadAsync(run, key)).Status == "Ready");
        await run.Host.StopAsync();

        var row = await ReadAsync(run, key);
        Assert.Equal(Line2 + "\n" + Line1, row.ResultText);
        Assert.Equal([Line2, Line1], Assert.IsType<string[]>(JsonSerializer.Deserialize<string[]>(Assert.IsType<string>(row.Evidence))));
        Assert.Equal((null, null, null, 1), (row.SourceText, row.FailureReason, row.NextAttemptAt, row.Attempts));
        Assert.Single(run.Chat);
    }

    [Fact]
    public async Task TransientFailuresAreFailedBetweenAttemptsAndRetryAfterOneThenFiveMinutesAcrossARestartWithAtMostThreeCalls()
    {
        var run = await ArrangeAsync();
        var key = await QueueAsync(run, Cv("retry"));
        run.Http.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");

        await run.PollAsync();
        var first = await ReadAsync(run, key);
        Assert.Equal(("Failed", CvTailoringHostedService.TransientReason, 1, Start.AddMinutes(1)), (first.Status, first.FailureReason, first.Attempts, first.NextAttemptAt));
        Assert.NotNull(first.SourceText);
        Assert.Null(first.ResultText);

        run.Time.Advance(TimeSpan.FromSeconds(59));
        await run.PollAsync();
        Assert.Single(run.Chat);

        // A restart during the wait: a new host over the same database keeps the schedule.
        var restarted = await ArrangeAsync(run.Database, run.Time);
        restarted.Http.Respond = run.Http.Respond;
        restarted.Time.Advance(TimeSpan.FromSeconds(1));
        await restarted.PollAsync();
        var second = await ReadAsync(restarted, key);
        Assert.Equal((2, restarted.Time.GetUtcNow().AddMinutes(5)), (second.Attempts, second.NextAttemptAt));

        restarted.Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await restarted.PollAsync();
        Assert.Single(restarted.Chat);
        restarted.Time.Advance(TimeSpan.FromSeconds(1));
        await restarted.PollAsync();
        restarted.Time.Advance(TimeSpan.FromHours(1));
        await restarted.PollAsync();

        var last = await ReadAsync(restarted, key);
        Assert.Equal(("Failed", 3, null, null), (last.Status, last.Attempts, last.NextAttemptAt, last.SourceText));
        Assert.Single(run.Chat);
        Assert.Equal(2, restarted.Chat.Count);
        Assert.Equal(
            [(key.OfferId, key.UploadId, 1, Start), (key.OfferId, key.UploadId, 2, Start.AddMinutes(1)), (key.OfferId, key.UploadId, 3, Start.AddMinutes(6))],
            await ReadAttemptRowsAsync(restarted));
    }

    [Fact]
    public async Task ADueRetryUsesTheOriginalCapturedCvAfterTheCvIsReplacedAndCreatesNoVersionForTheReplacement()
    {
        var run = await ArrangeAsync();
        var original = Cv("original");
        var key = await QueueAsync(run, original);
        run.Http.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.TooManyRequests, "{}");
        await run.PollAsync();
        await SaveCvAsync(run.Database, Cv("replacement").Replace(Line1, "- Replacement only line.", StringComparison.Ordinal));

        run.Http.Respond = _ => Selection(("b2", Line1));
        run.Time.Advance(TimeSpan.FromMinutes(1));
        await run.PollAsync();

        var row = await ReadAsync(run, key);
        Assert.Equal(("Ready", Line1), (row.Status, row.ResultText));
        Assert.Contains("original", run.Chat[^1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Replacement only line", run.Chat[^1].Body, StringComparison.Ordinal);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        Assert.Equal(1, await context.CvVersions.CountAsync());
    }

    public static TheoryData<string> ClosedGates => new() { "locked", "unapproved", "expired", "exhausted" };

    [Theory]
    [MemberData(nameof(ClosedGates))]
    public async Task AClosedGateSendsNothingReservesNothingAndLeavesTheVersionPending(string gate)
    {
        var run = await ArrangeAsync(locked: gate == "locked", allowance: gate == "exhausted" ? 1 : 10, approve: gate != "unapproved");
        if (gate == "exhausted")
        {
            var spent = await QueueAsync(run, Cv("spent"), attempts: 1, status: "Ready");
            await AddAttemptRowAsync(run, spent, 1, Start.AddMinutes(-5));
        }

        var attemptRows = (await ReadAttemptRowsAsync(run)).Count;

        var key = await QueueAsync(run, Cv("gated"));
        if (gate == "expired")
        {
            run.Time.Advance(CostApproval.Validity);
        }

        run.Sql.Clear();
        await run.PollAsync();

        var row = await ReadAsync(run, key);
        Assert.Equal(("Generating", 0), (row.Status, row.Attempts));
        Assert.Empty(run.Http.Requests);
        Assert.DoesNotContain(run.Sql.Commands, c => c.Contains("source_text", StringComparison.Ordinal) && c.Contains("SELECT", StringComparison.Ordinal) && !c.Contains("UPDATE", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Sql.Commands, c => c.Contains("attempts + 1", StringComparison.Ordinal));
        Assert.Equal(attemptRows, (await ReadAttemptRowsAsync(run)).Count);
    }

    [Fact]
    public async Task AVersionQueuedFortyDaysAgoTakesTheLastAttemptOfTheAllowanceAndTheNextVersionIsNotSent()
    {
        var run = await ArrangeAsync(allowance: 1);
        var old = await QueueAsync(run, Cv("old"), queuedAt: Start.AddDays(-40));
        var next = await QueueAsync(run, Cv("next"), queuedAt: Start);
        run.Http.Respond = _ => Selection(("b2", Line1));

        await run.PollAsync();

        Assert.Single(run.Chat);
        Assert.Equal(1, (await ReadAsync(run, old)).Attempts);
        var waiting = await ReadAsync(run, next);
        Assert.Equal(("Generating", 0), (waiting.Status, waiting.Attempts));
        Assert.Equal([(old.OfferId, old.UploadId, 1, Start)], await ReadAttemptRowsAsync(run));
    }

    [Fact]
    public async Task AnAttemptReservedYesterdayForAnOldVersionUsesUpTheAllowanceSoNeitherItsRetryNorANewVersionIsSent()
    {
        var run = await ArrangeAsync(allowance: 1);
        var old = await QueueAsync(run, Cv("old"), attempts: 1, queuedAt: Start.AddDays(-40));
        await ExecuteAsync(run.Database, retryDue: true, old.OfferId);
        await AddAttemptRowAsync(run, old, 1, Start.AddDays(-1));
        var fresh = await QueueAsync(run, Cv("fresh"), queuedAt: Start);
        run.Http.Respond = _ => Selection(("b2", Line1));

        await run.PollAsync();

        Assert.Empty(run.Chat);
        var retry = await ReadAsync(run, old);
        Assert.Equal(("Failed", 1), (retry.Status, retry.Attempts));
        var waiting = await ReadAsync(run, fresh);
        Assert.Equal(("Generating", 0), (waiting.Status, waiting.Attempts));
        Assert.Equal([(old.OfferId, old.UploadId, 1, Start.AddDays(-1))], await ReadAttemptRowsAsync(run));
    }

    [Fact]
    public async Task ARetryChecksTheApprovalAgainAndSendsNothingOnceItHasExpired()
    {
        var run = await ArrangeAsync();
        var key = await QueueAsync(run, Cv("expiry"));
        run.Http.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.BadGateway, "{}");
        await run.PollAsync();

        run.Time.Advance(CostApproval.Validity);
        await run.PollAsync();

        var row = await ReadAsync(run, key);
        Assert.Equal(("Failed", 1), (row.Status, row.Attempts));
        Assert.Single(run.Chat);
    }

    [Fact]
    public async Task TheReservationAndAttemptCountAreCommittedBeforeTheRequestIsSentAndKeptAfterAFailureWithoutUsage()
    {
        var run = await ArrangeAsync();
        var key = await QueueAsync(run, Cv("commit"));
        int? seenAttempts = null;
        run.Http.Respond = _ =>
        {
            using var connection = new NpgsqlConnection(run.Database);
            connection.Open();
            using var command = new NpgsqlCommand("SELECT attempts FROM cv_versions WHERE offer_id = @o", connection);
            command.Parameters.AddWithValue("o", key.OfferId);
            seenAttempts = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            return RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}");
        };

        await run.PollAsync();

        Assert.Equal(1, seenAttempts);
        Assert.Equal(1, (await ReadAsync(run, key)).Attempts);
    }

    [Fact]
    public async Task ASecondConsumerDoesNotDispatchAVersionWhoseLockIsHeld()
    {
        var run = await ArrangeAsync();
        var key = await QueueAsync(run, Cv("locked"));
        await using var holder = new NpgsqlConnection(run.Database);
        await holder.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@k, 0))", holder))
        {
            command.Parameters.AddWithValue("k", CvTailoringHostedService.LockName(new(key.OfferId, key.UploadId)));
            await command.ExecuteScalarAsync();
        }

        await run.PollAsync();

        Assert.Empty(run.Http.Requests);
        Assert.Equal(("Generating", 0), ((await ReadAsync(run, key)).Status, (await ReadAsync(run, key)).Attempts));
    }

    [Fact]
    public async Task TheLastReservationOfTheAllowanceAdmitsOnlyOneCall()
    {
        var run = await ArrangeAsync(allowance: 1);
        var first = await QueueAsync(run, Cv("one"));
        var second = await QueueAsync(run, Cv("two"));
        run.Http.Respond = _ => Selection(("b2", Line1));
        var other = await ArrangeAsync(run.Database, run.Time, allowance: 1, approve: false);
        other.Http.Respond = run.Http.Respond;

        await Task.WhenAll(run.PollAsync(), other.PollAsync());

        Assert.Equal(1, run.Chat.Count + other.Chat.Count);
        var attempts = (await ReadAsync(run, first)).Attempts + (await ReadAsync(run, second)).Attempts;
        Assert.Equal(1, attempts);
        Assert.Single(await ReadAttemptRowsAsync(run));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public async Task AnInterruptedCountedAttemptIsRecordedFailedAndNeverReplayed(int attempt, bool sent)
    {
        var run = await ArrangeAsync();
        var key = await QueueAsync(run, Cv("interrupted"), attempts: attempt - 1);
        if (attempt == 3)
        {
            await ExecuteAsync(run.Database, retryDue: true, key.OfferId);
        }

        using var stop = new CancellationTokenSource();
        // After a recorded send, the worker stops before the reply arrives.
        run.Http.Respond = _ =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };
        if (!sent)
        {
            // Stops after the reservation commit and before the send: the snapshot read sees the cancellation.
            run.Sql.OnCommand = c =>
            {
                if (c.Contains("source_text", StringComparison.Ordinal) && !c.Contains("UPDATE", StringComparison.Ordinal))
                {
                    stop.Cancel();
                }
            };
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.PollAsync(stop.Token));
        Assert.Equal(("Generating", attempt), ((await ReadAsync(run, key)).Status, (await ReadAsync(run, key)).Attempts));
        var sends = run.Http.Requests.Count;
        Assert.Equal(sent ? 1 : 0, sends);

        var resumed = await ArrangeAsync(run.Database, run.Time, approve: false);
        resumed.Http.Respond = _ => Selection(("b2", Line1));
        await resumed.PollAsync();

        var row = await ReadAsync(resumed, key);
        Assert.Equal(("Failed", CvTailoringHostedService.InterruptedReason, attempt), (row.Status, row.FailureReason, row.Attempts));
        Assert.Empty(resumed.Http.Requests);
        if (attempt == 3)
        {
            Assert.Equal((null, null), (row.NextAttemptAt, row.SourceText));
        }
        else
        {
            Assert.Equal(resumed.Time.GetUtcNow().AddMinutes(1), row.NextAttemptAt);
            resumed.Time.Advance(TimeSpan.FromMinutes(1));
            await resumed.PollAsync();
            Assert.Equal(("Ready", 2), ((await ReadAsync(resumed, key)).Status, (await ReadAsync(resumed, key)).Attempts));
            Assert.Single(resumed.Chat);
        }
    }

    public static TheoryData<string, string> TerminalFailures => new()
    {
        { "no_verified", "no_valid_blocks" },
        { "oversized", LlmInputTooLargeException.ReasonCode },
        { "rejected", CvTailoringHostedService.RejectedReason },
    };

    [Theory]
    [MemberData(nameof(TerminalFailures))]
    public async Task ATerminalFailureIsFailedWithoutRetryOrPayloadAndTheNextVersionStillRuns(string kind, string reason)
    {
        var limit = Encoding.UTF8.GetByteCount(Core.Cv.CvTailor.SystemPrompt) + 2000;
        var run = await ArrangeAsync(maxInput: kind == "oversized" ? limit : null);
        var key = await QueueAsync(run, kind == "oversized" ? Cv("big") + new string('x', 4000) + ".\n" : Cv("terminal"));
        run.Http.Respond = _ => kind switch
        {
            "no_verified" => Selection(("b2", "- Invented line.")),
            _ => RecordingHttpHandler.Json(HttpStatusCode.BadRequest, "{}"),
        };

        await run.PollAsync();

        var row = await ReadAsync(run, key);
        Assert.Equal(("Failed", reason, null, null, null, null), (row.Status, row.FailureReason, row.NextAttemptAt, row.SourceText, row.ResultText, row.Evidence));
        Assert.Equal(kind == "oversized" ? 0 : 1, run.Http.Requests.Count);
        run.Time.Advance(TimeSpan.FromHours(1));
        await run.PollAsync();
        Assert.Equal(kind == "oversized" ? 0 : 1, run.Http.Requests.Count);

        var next = await QueueAsync(run, Cv("next"));
        run.Http.Respond = _ => Selection(("b2", Line1));
        await run.PollAsync();
        Assert.Equal("Ready", (await ReadAsync(run, next)).Status);
    }

    [Fact]
    public async Task SpansAndLogsOfSuccessAndFailureCarryNoCvGeneratedOrProviderTextAndTheMatcherKnowsThem()
    {
        var run = await ArrangeAsync();
        var cvCanary = $"cvcanary{Guid.NewGuid():N}";
        var replyCanary = $"replycanary{Guid.NewGuid():N}";
        var providerCanary = $"providercanary{Guid.NewGuid():N}";
        var cv = Cv(cvCanary);
        var failing = await QueueAsync(run, cv);
        run.Http.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":\"" + providerCanary + "\"}");
        await run.PollAsync();
        await ExecuteAsync(run.Database, retryDue: false, failing.OfferId);

        var succeeding = await QueueAsync(run, cv);
        run.Http.Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(
            "{\"blocks\":[{\"block_id\":\"b2\",\"quote\":\"" + Line1 + "\"}],\"note\":\"" + replyCanary + "\"}", null));
        await run.PollAsync();
        Assert.Equal("Ready", (await ReadAsync(run, succeeding)).Status);
        run.Host.Services.GetRequiredService<TracerProvider>().ForceFlush();

        Assert.Equal(2, run.Spans.Spans.Count(s => s.Activity.OperationName == Core.Cv.CvTailor.SpanName));
        Assert.Contains(run.Spans.Spans, s => s.Activity.Status == ActivityStatusCode.Error);
        Assert.Contains(run.Logs.Entries, e => e.Category == typeof(CvTailoringHostedService).FullName && e.Level == LogLevel.Warning);
        var telemetry = string.Join('\n',
            run.Spans.Spans.SelectMany(s => s.Activity.TagObjects.Select(t => t.Key + "=" + t.Value)
                .Concat(s.Activity.Events.Select(e => e.Name + string.Join(',', e.Tags.Select(t => t.Value))))
                .Append(s.Activity.DisplayName).Append(s.Activity.StatusDescription ?? string.Empty))
            .Concat(run.Logs.Entries.SelectMany(e => e.AllText())));
        foreach (var canary in new[] { cvCanary, replyCanary, providerCanary, Line1 })
        {
            Assert.DoesNotContain(canary, telemetry, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(run.Logs.Entries, e => e.Exception is not null && e.Category == typeof(CvTailoringHostedService).FullName);
        var matcher = run.Host.Services.GetRequiredService<ProfileRedactionState>().Matcher;
        Assert.True(matcher.Matches("x " + cvCanary + " x"));
        Assert.True(matcher.Matches("x " + replyCanary + " x"));
        Assert.True(matcher.Matches("x " + Line1 + " x"));
    }

    // ---- harness ---------------------------------------------------------------------------------------------

    private static string Cv(string marker) => $"Experience {marker}\n{Line1}\n{Line2}\n";

    private static HttpResponseMessage Selection(params (string Id, string Quote)[] picks) =>
        RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(
            JsonSerializer.Serialize(new { blocks = picks.Select(p => new { block_id = p.Id, quote = p.Quote }) }),
            """{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150,"cost":0.00042}"""));

    private async Task<Arranged> ArrangeAsync(
        string? database = null, FakeTimeProvider? time = null, bool locked = false, long allowance = 10, bool approve = true, int? maxInput = null)
    {
        database ??= await postgres.CreateMigratedDatabaseAsync();
        time ??= new FakeTimeProvider(Start);
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            [PrivateDataGuard.EnabledSetting] = locked ? "false" : "true",
            ["Llm:Steps:Tailoring:Model"] = TailoringModel,
            ["Llm:Limits:Tailoring:MaxInputTokens"] = (maxInput ?? 20000).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Llm:Limits:Tailoring:MaxOutputTokens"] = "500",
            [CostProjection.Volumes.TailoringAttemptsPerMonth] = allowance.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [TelemetryTestSettings.LlmExtractionModel] = "synthetic/extract-pinned",
            [TelemetryTestSettings.LlmRankingModel] = "synthetic/rank-pinned",
            // The shipped appsettings.json pins a judge model; blank here means no criteria-judge step.
            ["Llm:Steps:CriteriaJudge:Model"] = string.Empty,
            [TelemetryTestSettings.LlmEmbeddingModel] = "synthetic/embed-pinned",
            ["Llm:Limits:Extraction:MaxInputTokens"] = "10000",
            ["Llm:Limits:Extraction:MaxOutputTokens"] = "1000",
            ["Llm:Limits:Ranking:MaxInputTokens"] = "20000",
            ["Llm:Limits:Ranking:MaxOutputTokens"] = "500",
            ["Llm:Limits:Embeddings:MaxInputTokens"] = "2000",
            ["Llm:Limits:Embeddings:MaxBatchSize"] = "16",
            [CostProjection.Volumes.ExtractedOffersPerDay] = "20",
            [CostProjection.Volumes.RankedOffersPerDay] = "10",
            [CostProjection.Volumes.EmbeddedInputsPerDay] = "45",
            [CostProjection.Volumes.CvReplacementsPerMonth] = "2",
            [CostProjection.Volumes.OffersRescoredPerCvReplacement] = "5",
            ["Pipeline:RunAt"] = "06:00:00",
        };
        string[] models = ["synthetic/extract-pinned", "synthetic/rank-pinned", TailoringModel];
        for (var i = 0; i < models.Length; i++)
        {
            settings[$"CostProjection:Prices:{i}:Model"] = models[i];
            settings[$"CostProjection:Prices:{i}:InputUsdPerMillionTokens"] = "0.1";
            settings[$"CostProjection:Prices:{i}:OutputUsdPerMillionTokens"] = "0.4";
            settings[$"CostProjection:Prices:{i}:RequestOverheadTokens"] = "100";
            settings[$"CostProjection:Prices:{i}:RequestUsd"] = "0.0001";
            settings[$"CostProjection:Prices:{i}:TokenBound"] = "utf8-bytes";
            settings[$"CostProjection:Prices:{i}:Coverage"] = "all-charges";
        }

        settings["CostProjection:Prices:3:Model"] = "synthetic/embed-pinned";
        settings["CostProjection:Prices:3:InputUsdPerMillionTokens"] = "0.02";
        settings["CostProjection:Prices:3:RequestOverheadTokens"] = "100";
        settings["CostProjection:Prices:3:RequestUsd"] = "0.001";
        settings["CostProjection:Prices:3:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:3:Coverage"] = "all-charges";

        var http = new RecordingHttpHandler();
        var sql = new SqlLog();
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("tailoring")));
        builder.Services.AddHttpClient(LlmServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => http);
        builder.Services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
        var spans = new InMemorySpans();
        spans.AttachTo(builder.Services);
        var logs = new CollectingLoggerProvider();
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        var host = builder.Build();
        _hosts.Add(host);
        _ = host.Services.GetRequiredService<TracerProvider>();
        var arranged = new Arranged(host, database, time, http, sql, spans, logs);
        if (approve)
        {
            var configuration = host.Services.GetRequiredService<IConfiguration>();
            var projection = CostProjection.Evaluate(configuration);
            Assert.True(projection.Approved, projection.Reason);
            await using var context = PostgresContainerFixture.NewContext(database);
            context.CostApprovals.Add(new CostApproval(
                CostApprovals.EnvironmentOf(configuration, "Production"), Assert.IsType<string>(projection.AssumptionsHash),
                projection.MonthlyUsd, projection.Warning, "[]", time.GetUtcNow().AddMinutes(-1)));
            await context.SaveChangesAsync();
        }

        return arranged;
    }

    private static async Task<(long OfferId, Guid UploadId)> QueueAsync(
        Arranged run, string cv, int attempts = 0, string status = "Generating", DateTimeOffset? queuedAt = null)
    {
        var externalId = $"offer-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{externalId}}" }""";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var raw = new RawOffer("fixture", externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        var offer = new Offer("Synthetic Engineer", $"https://example.test/offers/{externalId}", raw.Id) { Company = "Acme Synthetic" };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        var upload = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(run.Database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, attempts, queued_at) VALUES (@o, @u, @s, @t, @a, @q)", connection);
        command.Parameters.AddWithValue("o", offer.Id);
        command.Parameters.AddWithValue("u", upload);
        command.Parameters.AddWithValue("s", status);
        command.Parameters.AddWithValue("t", status == "Ready" ? DBNull.Value : cv);
        command.Parameters.AddWithValue("a", attempts);
        command.Parameters.AddWithValue("q", queuedAt ?? run.Time.GetUtcNow());
        await command.ExecuteNonQueryAsync();
        return (offer.Id, upload);
    }

    /// <summary>Records a committed attempt of the version in cv_tailoring_attempts, as an earlier reservation did.</summary>
    private static async Task AddAttemptRowAsync(Arranged run, (long OfferId, Guid UploadId) key, int attempt, DateTimeOffset reservedAt)
    {
        await using var connection = new NpgsqlConnection(run.Database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at) VALUES (@o, @u, @a, @r)", connection);
        command.Parameters.AddWithValue("o", key.OfferId);
        command.Parameters.AddWithValue("u", key.UploadId);
        command.Parameters.AddWithValue("a", attempt);
        command.Parameters.AddWithValue("r", reservedAt);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every row of cv_tailoring_attempts, in key order.</summary>
    private static async Task<List<(long OfferId, Guid UploadId, int Attempt, DateTimeOffset ReservedAt)>> ReadAttemptRowsAsync(Arranged run)
    {
        await using var connection = new NpgsqlConnection(run.Database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT offer_id, upload_id, attempt, reserved_at FROM cv_tailoring_attempts ORDER BY offer_id, upload_id, attempt", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(long, Guid, int, DateTimeOffset)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt64(0), reader.GetGuid(1), reader.GetInt32(2), new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero)));
        }

        return rows;
    }

    private static async Task SaveCvAsync(string database, string text)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var guard = new PrivateDataGuard(
            FixedEnvironmentVariables.Staging(),
            new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
            new NamedHostEnvironment(Environments.Production));
        await Core.Cv.OwnerCvStore.SaveAsync(
            context, guard, Encoding.UTF8.GetBytes("synthetic cv file"), "cv.pdf", Core.Cv.CvContentType.Pdf, text, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>Makes the version a due retry (<paramref name="retryDue"/>), or deletes it.</summary>
    private static async Task ExecuteAsync(string database, bool retryDue, long offerId)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = retryDue
            ? new NpgsqlCommand("UPDATE cv_versions SET status = 'Failed', next_attempt_at = '2000-01-01' WHERE offer_id = @o", connection)
            : new NpgsqlCommand("DELETE FROM cv_versions WHERE offer_id = @o", connection);
        command.Parameters.AddWithValue("o", offerId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Row> ReadAsync(Arranged run, (long OfferId, Guid UploadId) key)
    {
        await using var connection = new NpgsqlConnection(run.Database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT status, source_text, result_text, evidence::text, attempts, failure_reason, next_attempt_at FROM cv_versions WHERE offer_id = @o AND upload_id = @u",
            connection);
        command.Parameters.AddWithValue("o", key.OfferId);
        command.Parameters.AddWithValue("u", key.UploadId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new Row(
            reader.GetString(0), Text(1), Text(2), Text(3), reader.GetInt32(4), Text(5),
            reader.IsDBNull(6) ? null : new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero));
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }

    /// <summary>Records every EF Core command's text and can react to one before it runs.</summary>
    private sealed class SqlLog : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _commands = new();

        public Action<string>? OnCommand { get; set; }

        public IReadOnlyList<string> Commands => [.. _commands];

        public void Clear() => _commands.Clear();

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command.CommandText);
            return ValueTask.FromResult(result);
        }

        private void Record(string text)
        {
            _commands.Enqueue(text);
            OnCommand?.Invoke(text);
        }
    }

    private sealed record Row(string Status, string? SourceText, string? ResultText, string? Evidence, int Attempts, string? FailureReason, DateTimeOffset? NextAttemptAt);

    private sealed record Arranged(
        IHost Host, string Database, FakeTimeProvider Time, RecordingHttpHandler Http, SqlLog Sql, InMemorySpans Spans, CollectingLoggerProvider Logs)
    {
        public List<RecordedLlmRequest> Chat => Http.Requests.Where(r => r.Uri?.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) == true).ToList();

        public Task PollAsync(CancellationToken cancellationToken = default) =>
            Host.Services.GetServices<IHostedService>().OfType<CvTailoringHostedService>().Single().ProcessDueAsync(cancellationToken);
    }
}
