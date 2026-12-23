using System.Diagnostics;
using System.Net;
using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests;

/// <summary>
/// The worker host's telemetry carries no content: exception messages and stacks, EF parameters, HTTP bodies and
/// framework log values never reach exported spans, exported logs or stdout, while exception types still do.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class ContentFreeTelemetryTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Placeholder = "[omitted]";
    private const string StackFramePrefix = "   at ";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AFailingHeartbeatExportsOnlyTheExceptionTypeAndNeverItsMessageOrStack()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var clock = new CanaryThrowingClockForWorkerTelemetry(canary.Value);
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, clock, logs))
        {
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            await host.StartAsync();

            clock.FailClockReads = true;
            clock.Advance(TimeSpan.FromMinutes(1));
            await WaitUntil(() => lifetime.ApplicationStopping.IsCancellationRequested);
            await host.StopAsync();
        }

        // The host still stops itself as before, and other providers still see the original exception.
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Exception is InvalidOperationException);

        Assert.True(await langfuse.WaitUntilAsync(r => HeartbeatSpans(r).Any()), "the heartbeat span never reached Langfuse");
        Assert.True(await otlp.WaitUntilAsync(r => HeartbeatSpans(r).Any() && FailureLogs(r).Any()), "the heartbeat span or failure log never reached OTLP");
        foreach (var receiver in new[] { langfuse, otlp })
        {
            var heartbeat = Assert.Single(HeartbeatSpans(receiver.Requests));
            Assert.Equal(2UL, heartbeat.StatusCode); // STATUS_CODE_ERROR
            Assert.Equal(nameof(InvalidOperationException), heartbeat.StatusMessage);
        }

        // The host logs the failure at Error ("BackgroundService failed") and then at Critical (stopping the host).
        // The pipeline scheduler reads the same clock, so depending on timing it can fail too and add its own record.
        var failures = FailureLogs(otlp.Requests).Where(l => l.SeverityNumber == Otlp.SeverityError).ToList();
        Assert.NotEmpty(failures);
        Assert.All(failures, failure => Assert.Equal("System.InvalidOperationException", failure.Attributes["exception.type"].Text));
        Assert.All(FailureLogs(otlp.Requests), l =>
        {
            Assert.False(l.Attributes.ContainsKey("exception.message"));
            Assert.False(l.Attributes.ContainsKey("exception.stacktrace"));
        });

        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
        AssertAbsent(nameof(CanaryThrowingClockForWorkerTelemetry), output, langfuse, otlp);
        AssertAbsent(StackFramePrefix, output, langfuse, otlp);
        Assert.Contains(output.Lines, line => line.Contains("InvalidOperationException", StringComparison.Ordinal));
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
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), logs, database))
        {
            await host.StartAsync();
            using (var scope = host.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
                var title = canary.Value;
                var found = await context.Offers.Where(o => o.Title == title).ToListAsync();
                Assert.Empty(found);

                // Sensitive-data logging stays off in the resolved options, independently of what the sinks strip.
                Assert.False(context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.IsSensitiveDataLoggingEnabled ?? false);
            }

            await host.StopAsync();
        }

        Assert.True(await otlp.WaitUntilAsync(r => ExecutedCommandLogs(r).Any()), "no executed-command log record was exported");
        // The unfiltered collecting provider never saw the parameter either: EF sensitive-data and Npgsql parameter logging are off.
        Assert.Contains(logs.Entries, e => e.Category == DbLoggerCategory.Database.Command.Name && e.Message.StartsWith("Executed DbCommand", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(text => text.Contains(canary.Value, StringComparison.Ordinal)));
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task AnOutgoingHttpBodyNeverReachesTelemetryWhileTheClientSpanIsStillExported()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await using var target = new OtlpTestReceiver(HttpStatusCode.Accepted);
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), new CollectingLoggerProvider()))
        {
            await host.StartAsync();
            using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("content-free-test");
            using var body = new StringContent($"{{\"note\":\"{canary.Value}\"}}", Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(new Uri($"{target.BaseUrl}/upload"), body);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            await host.StopAsync();
        }

        // The target got the body: the canary really was sent.
        Assert.Contains(target.Requests, r => Encoding.UTF8.GetString(r.Body).Contains(canary.Value, StringComparison.Ordinal));
        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedSpans(r.Where(x => x.Path == "/v1/traces")).Any(IsClientSpanTo(target))),
            "the outgoing client span was not exported");
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task FrameworkCategoryStringValuesAreReplacedWhileTheTemplateAndSeverityAreKept()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        string[] categories = ["Microsoft.Test.Canary", "System.Test.Canary", "Npgsql.Test.Canary"];
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), new CollectingLoggerProvider()))
        {
            await host.StartAsync();
            var factory = host.Services.GetRequiredService<ILoggerFactory>();
            foreach (var category in categories)
            {
                LogStructured(factory.CreateLogger(category), LogLevel.Warning, "Framework entry {Detail}", ("Detail", $"value {canary.Value}"));
            }

            await host.StopAsync();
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
    public async Task AJobRadarCategoryKeepsItsCleanStringValueUnchanged()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var value = $"clean value {Guid.NewGuid():N}";
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), new CollectingLoggerProvider()))
        {
            await host.StartAsync();
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JobRadar.Worker.Tests.ContentFree");
            LogStructured(logger, LogLevel.Information, "JobRadar entry {Detail}", ("Detail", value));
            await host.StopAsync();
        }

        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body == "JobRadar entry {Detail}")),
            "the JobRadar log record was not exported");
        var record = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), l => l.Body == "JobRadar entry {Detail}");
        Assert.Equal(value, record.Attributes["Detail"].Text);
    }

    private static IEnumerable<Otlp.DetailedSpan> HeartbeatSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == HeartbeatService.ActivityName);

    [Fact]
    public async Task AnExceptionRecordedOnASpanKeepsOnlyItsType()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), new CollectingLoggerProvider()))
        {
            await host.StartAsync();
            using (var span = JobRadarActivitySources.ActivitySource.StartActivity("content-free exception event"))
            {
                Assert.NotNull(span);
                span.AddException(new InvalidOperationException($"failed: {canary.Value}"));
            }

            await host.StopAsync();
        }

        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.True(
                await receiver.WaitUntilAsync(r => Otlp.DetailedSpans(r.Where(x => x.Path == "/v1/traces")).Any(s => s.Name == "content-free exception event")),
                "the span was not exported");
            var span = Assert.Single(Otlp.DetailedSpans(receiver.On("/v1/traces")), s => s.Name == "content-free exception event");
            var exceptionEvent = Assert.Single(span.Events);
            Assert.Equal("System.InvalidOperationException", exceptionEvent.Attributes["exception.type"].Text);
        }

        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
        AssertAbsent(StackFramePrefix, output, langfuse, otlp);
    }

    [Fact]
    public async Task AnExceptionWithCallerTagsAndAPrebuiltExceptionEventKeepOnlyTheirType()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), new CollectingLoggerProvider()))
        {
            await host.StartAsync();
            using (var span = JobRadarActivitySources.ActivitySource.StartActivity("content-free caller exception events"))
            {
                Assert.NotNull(span);
                span.AddException(
                    new InvalidOperationException($"failed: {canary.Value}"),
                    new TagList { { "exception.message", $"caller {canary.Value}" }, { "note", canary.Value } });
                span.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
                {
                    { "exception.type", "System.TimeoutException" },
                    { "exception.message", $"prebuilt {canary.Value}" },
                    { "exception.stacktrace", $"{StackFramePrefix}Prebuilt.Frame() {canary.Value}" },
                }));
                span.AddEvent(new ActivityEvent("checkpoint", tags: new ActivityTagsCollection { { "step", "kept" } }));
            }

            await host.StopAsync();
        }

        foreach (var receiver in new[] { langfuse, otlp })
        {
            Assert.True(
                await receiver.WaitUntilAsync(r => Otlp.DetailedSpans(r.Where(x => x.Path == "/v1/traces")).Any(s => s.Name == "content-free caller exception events")),
                "the span was not exported");
            var span = Assert.Single(Otlp.DetailedSpans(receiver.On("/v1/traces")), s => s.Name == "content-free caller exception events");
            var exceptionEvents = span.Events.Where(e => e.Name == "exception").ToList();
            Assert.Equal(2, exceptionEvents.Count);
            Assert.Equal(["System.InvalidOperationException", "System.TimeoutException"], exceptionEvents.Select(e => e.Attributes["exception.type"].Text));
            Assert.All(exceptionEvents, e => Assert.Equal(["exception.type"], e.Attributes.Keys));
            var checkpoint = Assert.Single(span.Events, e => e.Name == "checkpoint");
            Assert.Equal("kept", checkpoint.Attributes["step"].Text);
        }

        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
        AssertAbsent(StackFramePrefix, output, langfuse, otlp);
    }

    [Fact]
    public async Task AFrameworkRecordWithoutATemplateIsExportedWithAPlaceholderBody()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), logs))
        {
            await host.StartAsync();
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Test.Untemplated");
            logger.Log(
                LogLevel.Error,
                default,
                $"state {canary.Value}",
                new InvalidOperationException($"failed: {canary.Value}"),
                (state, exception) => $"{state} {exception}");
            await host.StopAsync();
        }

        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.ScopeName == "Microsoft.Test.Untemplated")),
            "the untemplated framework record was not exported");
        var record = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), l => l.ScopeName == "Microsoft.Test.Untemplated");
        Assert.Equal(Placeholder, record.Body);
        Assert.Equal(Otlp.SeverityError, record.SeverityNumber);
        Assert.Equal("System.InvalidOperationException", record.Attributes["exception.type"].Text);

        // Other providers still get the original record.
        var original = Assert.Single(logs.Entries, e => e.Category == "Microsoft.Test.Untemplated");
        Assert.IsType<InvalidOperationException>(original.Exception);
        Assert.Contains(canary.Value, original.Message, StringComparison.Ordinal);

        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
        AssertAbsent(StackFramePrefix, output, langfuse, otlp);
    }

    [Fact]
    public async Task AnExceptionAwareFormatterInAJobRadarCategoryWritesOnlyTheTypeToStdout()
    {
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var value = $"clean value {Guid.NewGuid():N}";
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), logs))
        {
            await host.StartAsync();
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JobRadar.Worker.Tests.ExceptionAware");
            var state = new List<KeyValuePair<string, object?>>
            {
                new("Detail", value),
                new("{OriginalFormat}", "JobRadar failure {Detail}"),
            };
            logger.Log(
                LogLevel.Error,
                default,
                state,
                ThrowAndCatch(canary.Value),
                (s, exception) => $"JobRadar failure {value}: {exception?.Message} {exception}");
            await host.StopAsync();
        }

        // The exported record keeps the JobRadar value; the original exception still reaches other providers.
        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body == "JobRadar failure {Detail}")),
            "the JobRadar record was not exported");
        var record = Assert.Single(Otlp.DetailedLogs(otlp.On("/v1/logs")), l => l.Body == "JobRadar failure {Detail}");
        Assert.Equal(value, record.Attributes["Detail"].Text);
        var original = Assert.Single(logs.Entries, e => e.Category == "JobRadar.Worker.Tests.ExceptionAware");
        Assert.Contains(canary.Value, original.Exception?.Message ?? string.Empty, StringComparison.Ordinal);

        Assert.Contains(output.Lines, line => line.Contains(value, StringComparison.Ordinal));
        Assert.Contains(output.Lines, line => line.Contains("System.InvalidOperationException", StringComparison.Ordinal));
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
        AssertAbsent(StackFramePrefix, output, langfuse, otlp);
        AssertAbsent(nameof(ThrowAndCatch), output, langfuse, otlp);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANpgsqlCommandParameterNeverReachesTheLogsWhileDriverLoggingIsOn()
    {
        var canary = TelemetryCanary.Create();
        var database = await postgres.CreateMigratedDatabaseAsync();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp, new FakeTimeProvider(), logs, database))
        {
            await host.StartAsync();
            var connections = host.Services.GetRequiredService<JobRadar.Core.Database.IDbConnectionFactory>();
            await using (var connection = await connections.OpenConnectionAsync(CancellationToken.None))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT count(*) FROM offers WHERE title = @title";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "title";
                parameter.Value = canary.Value;
                command.Parameters.Add(parameter);
                Assert.Equal(0L, await command.ExecuteScalarAsync());
            }

            await host.StopAsync();
        }

        // The driver's own command log reached the unsanitized collecting provider, without the bound value.
        Assert.Contains(logs.Entries, e => e.Category == "Npgsql.Command" && e.Message.Contains("SELECT count(*) FROM offers", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(text => text.Contains(canary.Value, StringComparison.Ordinal)));
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    private static InvalidOperationException ThrowAndCatch(string canary)
    {
        try
        {
            throw new InvalidOperationException($"failed: {canary}");
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    // ---- M1-T5 AC14: saved preferences echoed by the ranking model never reach telemetry or the console ---------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACanaryInTheSavedPreferencesEchoedIntoReasonGapsAndAnInvalidAnswerNeverReachesTelemetryOrStdout()
    {
        var canary = TelemetryCanary.Create();
        var database = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            await OwnerProfileStore.SaveAsync(context, $"Fictional preferences: retrieval teams. {canary}", DateTimeOffset.UtcNow, CancellationToken.None);
        }

        var root = Directory.CreateTempSubdirectory("job-radar-canary-run-").FullName;
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var ranking = new ScriptedChatClient()
            .On("synthetic-001", ScriptedAnswer.Reply(RankingAnswer(80, $"Fits the saved wish {canary}.", [$"gap {canary}"])))
            .On("synthetic-002", ScriptedAnswer.Reply($"not json {canary}"));
        Dictionary<string, OfferScore> scores;
        try
        {
            using var output = new CapturedConsole();
            using (var host = BuildPipelineHost(langfuse, otlp, database, root, ranking))
            {
                await host.StartAsync();
                var summary = await host.Services.GetRequiredService<JobRadar.Core.Pipeline.IDailyPipeline>()
                    .RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
                Assert.All(summary.Stages, s => Assert.Equal(JobRadar.Core.Pipeline.PipelineStageStatus.Succeeded, s.Status));
                await host.StopAsync();
            }

            await using (var context = PostgresContainerFixture.NewContext(database))
            {
                scores = await (
                    from score in context.OfferScores.AsNoTracking()
                    join offer in context.Offers on score.OfferId equals offer.Id
                    select new { offer.Url, score })
                    .ToDictionaryAsync(x => x.Url.EndsWith("synthetic-001", StringComparison.Ordinal) ? "001" : "002", x => x.score);
            }

            // Positive proof first: the echo was stored, the invalid offer used up its attempts, and ranking telemetry arrived.
            Assert.Equal(ScoreStatus.Succeeded, scores["001"].Status);
            Assert.Contains(canary.Value, scores["001"].Reason, StringComparison.Ordinal);
            Assert.Contains(scores["001"].Gaps ?? [], g => g.Contains(canary.Value, StringComparison.Ordinal));
            Assert.Equal((ScoreStatus.Failed, 2), (scores["002"].Status, scores["002"].Attempts));
            Assert.Equal(2, ranking.CallsFor("synthetic-002").Count);
            Assert.True(
                await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Count(span => span.Name == JobRadar.Core.Ranking.RankingJob.SpanName) == 2),
                "the ranking spans never reached OTLP");
            Assert.True(
                await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Count(span => span.Name == JobRadar.Core.Ranking.RankingJob.SpanName) == 2),
                "the ranking spans never reached Langfuse");
            Assert.True(
                await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.ScopeName == typeof(JobRadar.Core.Ranking.RankingJob).FullName)),
                "no ranking log reached OTLP");

            canary.AssertAbsentFrom(langfuse, otlp);
            canary.AssertAbsentFrom(output);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- M1-T9 AC8: a canary company hard filter that rejects an offer never reaches telemetry or the console -----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACanaryCompanyHardFilterThatRejectsAnOfferIsReportedByIdAndNeverReachesTelemetryOrStdout()
    {
        var canary = TelemetryCanary.Create();
        var database = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            await OwnerProfileStore.SaveAsync(context, "Fictional preferences: retrieval teams.", DateTimeOffset.UtcNow, CancellationToken.None);
            var guard = new PrivateDataGuard(
                FixedEnvironmentVariables.Staging(),
                new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
                new NamedHostEnvironment(Environments.Production));
            var filters = Assert.IsType<HardFilters>(HardFilters.Validate(new HardFilterInput(Company: canary.Value)).Filters);
            Assert.NotNull(await OwnerProfileStore.SaveHardFiltersAsync(guard, context, filters, DateTimeOffset.UtcNow, CancellationToken.None));
        }

        var root = Directory.CreateTempSubdirectory("job-radar-canary-filter-").FullName;
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        var extraction = new ScriptedChatClient()
            .On("synthetic-001", ScriptedAnswer.Reply(ExtractionAnswer("001")))
            .On("synthetic-002", ScriptedAnswer.Reply(ExtractionAnswer("002", company: canary.Value)));
        var ranking = new ScriptedChatClient().On("synthetic-001", ScriptedAnswer.Reply(RankingAnswer(80, "Fits.", [])));
        try
        {
            using var output = new CapturedConsole();
            JobRadar.Core.Pipeline.PipelineRunSummary summary;
            using (var host = BuildPipelineHost(langfuse, otlp, database, root, ranking, extraction))
            {
                await host.StartAsync();
                summary = await host.Services.GetRequiredService<JobRadar.Core.Pipeline.IDailyPipeline>()
                    .RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
                await host.StopAsync();
            }

            long rejected;
            await using (var context = PostgresContainerFixture.NewContext(database))
            {
                rejected = await context.Offers.AsNoTracking().Where(o => o.Company == canary.Value).Select(o => o.Id).SingleAsync();
            }

            // Positive proof first: the canary offer was rejected and reported by id, and the run's telemetry arrived.
            Assert.All(summary.Stages, s => Assert.Equal(JobRadar.Core.Pipeline.PipelineStageStatus.Succeeded, s.Status));
            Assert.Empty(ranking.CallsFor("synthetic-002"));
            Assert.Equal(new JobRadar.Core.Pipeline.HardFilterRejectionReport(1, [rejected]), summary.HardFilterRejections);
            Assert.True(
                await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(span => span.Name == JobRadar.Core.Pipeline.DailyPipeline.RunSpanName)),
                "the pipeline run span never reached OTLP");
            Assert.True(
                await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Any(span => span.Name == JobRadar.Core.Pipeline.DailyPipeline.RunSpanName)),
                "the pipeline run span never reached Langfuse");
            Assert.True(
                await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.ScopeName == typeof(JobRadar.Core.Ranking.RankingJob).FullName)),
                "no ranking log reached OTLP");

            canary.AssertAbsentFrom(langfuse, otlp);
            canary.AssertAbsentFrom(output);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string RankingAnswer(int score, string reason, string[] gaps) => new System.Text.Json.Nodes.JsonObject
    {
        ["score"] = score,
        ["reason"] = reason,
        ["gaps"] = new System.Text.Json.Nodes.JsonArray(gaps.Select(g => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(g)).ToArray()),
    }.ToJsonString();

    private static string ExtractionAnswer(string fixture, string? company = null) => new System.Text.Json.Nodes.JsonObject
    {
        ["title"] = $"Synthetic Engineer {fixture}",
        ["company"] = company ?? $"Fictional Company {fixture}",
        ["seniority"] = "senior",
        ["contractTypes"] = new System.Text.Json.Nodes.JsonArray("B2B"),
        ["salaryRanges"] = new System.Text.Json.Nodes.JsonArray(),
        ["workMode"] = "remote",
        ["locations"] = new System.Text.Json.Nodes.JsonArray($"Invented City {fixture}"),
        ["requiredSkills"] = new System.Text.Json.Nodes.JsonArray("C#"),
        ["niceToHaveSkills"] = new System.Text.Json.Nodes.JsonArray(),
        ["postedDate"] = null,
        ["url"] = $"https://example.test/offers/synthetic-{fixture}",
    }.ToJsonString();

    /// <summary>
    /// A guard-open worker host (staging markers and the flag) exporting to Langfuse and OTLP, over two fixture offers,
    /// scripted extraction and embeddings, <paramref name="ranking"/>, the legacy digest settings and no profile.md.
    /// </summary>
    private static IHost BuildPipelineHost(
        OtlpTestReceiver langfuse, OtlpTestReceiver otlp, string database, string root, ScriptedChatClient ranking, ScriptedChatClient? extraction = null)
    {
        var fixtures = Directory.CreateDirectory(Path.Combine(root, "fixtures")).FullName;
        foreach (var fixture in new[] { "001", "002" })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures", $"offer-{fixture}.json"), Path.Combine(fixtures, $"offer-{fixture}.json"));
        }

        var contentRoot = Directory.CreateDirectory(Path.Combine(root, "content")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(contentRoot, "appsettings.json"));
        var keys = SyntheticLangfuseKeys.Create("content-free-ranking");
        var settings = PrivateDataTestSettings.Open();
        settings[TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue;
        settings[TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue;
        settings[TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl;
        settings[TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl;
        settings[TelemetryTestSettings.LlmEmbeddingModel] = "synthetic/embed-pinned";
        settings["Logging:LogLevel:Default"] = "Trace";
        // The shipped settings cap these at Warning (#358); this host opts back in to see the executed-command lines.
        settings["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Trace";
        settings["Logging:LogLevel:Npgsql"] = "Trace";
        settings["ConnectionStrings:JobRadar"] = database;
        settings["Ingestion:Sources:fixture:Enabled"] = "true";
        settings["Ingestion:Sources:fixture:Directory"] = fixtures;
        settings["Digest:LinkSigningKey"] = string.Concat(Enumerable.Repeat("synthetic-canary-signing-", 2)) + Guid.NewGuid().ToString("N");
        settings["Digest:FeedbackBaseUrl"] = "https://feedback.example.test/digest/feedback";
        settings["Digest:Delivery:Directory"] = Directory.CreateDirectory(Path.Combine(root, "delivery")).FullName;
        // File delivery is opt-in (#65); this run exercises every stage, delivery included.
        settings["Digest:Delivery:Enabled"] = "true";
        var builder = WorkerHost.CreateBuilder(["--contentRoot", contentRoot, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, extraction ?? new ScriptedChatClient()
            .On("synthetic-001", ScriptedAnswer.Reply(ExtractionAnswer("001")))
            .On("synthetic-002", ScriptedAnswer.Reply(ExtractionAnswer("002"))));
        builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, ranking);
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ScriptedEmbeddingGenerator());
        // The prompt provider must never reach the real Langfuse: the fake answers 500, so the run keeps the embedded prompts.
        builder.Services.AddHttpClient(LangfusePromptProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new RecordingHttpHandler
        {
            Respond = _ => RecordingHttpHandler.Json(HttpStatusCode.InternalServerError, "{}"),
        });
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    private static IEnumerable<Otlp.DetailedLog> FailureLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.Attributes.ContainsKey("exception.type"));

    private static IEnumerable<Otlp.DetailedLog> ExecutedCommandLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.ScopeName == DbLoggerCategory.Database.Command.Name && l.Body.StartsWith("Executed DbCommand", StringComparison.Ordinal));

    private static Func<Otlp.DetailedSpan, bool> IsClientSpanTo(OtlpTestReceiver target) =>
        span => span.Attributes.TryGetValue("server.port", out var port) && port.Text == target.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);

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

    private static IHost BuildHost(
        OtlpTestReceiver langfuse,
        OtlpTestReceiver otlp,
        TimeProvider time,
        CollectingLoggerProvider logs,
        string? connectionString = null)
    {
        var keys = SyntheticLangfuseKeys.Create("content-free");
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
            [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
            [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
            [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
            ["Logging:LogLevel:Default"] = "Trace",
            // The shipped settings cap these at Warning (#358); this host opts back in to see the executed-command lines.
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Trace",
            ["Logging:LogLevel:Npgsql"] = "Trace",
            ["ConnectionStrings:JobRadar"] = connectionString,
        }));
        builder.Services.AddSingleton(time);
        builder.Services.AddHttpClient("content-free-test");
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    private static void LogStructured(ILogger logger, LogLevel level, string template, params (string Key, object? Value)[] properties)
    {
        var state = properties
            .Select(p => new KeyValuePair<string, object?>(p.Key, p.Value))
            .Append(new KeyValuePair<string, object?>("{OriginalFormat}", template))
            .ToList();
        logger.Log(level, default, state, null, (s, _) => string.Join(' ', s.Select(p => Convert.ToString(p.Value, System.Globalization.CultureInfo.InvariantCulture))));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < WaitLimit, "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    /// <summary>A fake clock whose reads throw, once armed, an exception carrying a canary; its name must never reach telemetry.</summary>
    private sealed class CanaryThrowingClockForWorkerTelemetry(string canary) : FakeTimeProvider
    {
        public bool FailClockReads { get; set; }

        public override DateTimeOffset GetUtcNow() =>
            FailClockReads
                ? throw new InvalidOperationException($"clock failed: {canary}")
                : base.GetUtcNow();
    }
}
