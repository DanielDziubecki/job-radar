using System.Collections.Concurrent;
using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.Storage;
using JobRadar.Worker.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// M1-T9: the worker's run-now service in the real worker host on a migrated Postgres database, with a fake clock, fake
/// source adapters and a scripted extraction client. Connections carry a short CommandTimeout, so a lock wait that
/// honoured it would fail inside the test.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class RunNowServiceTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    /// <summary>Longer than the connections' one-second CommandTimeout.</summary>
    private static readonly TimeSpan LongerThanCommandTimeout = TimeSpan.FromSeconds(2.5);

    /// <summary>09:00 in Warsaw: the next scheduled run (06:00) is a day away.</summary>
    private static readonly DateTimeOffset Start = new(2027, 6, 1, 7, 0, 0, TimeSpan.Zero);

    // ---- AC1 / AC11: a requested source is fetched alone within a poll and its row records the result ------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequestedSourceIsFetchedAloneWithinAPollRecordsItsCountsAndClearsTheRequest()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.RssKind, settings => settings.Url == "https://a.example.test/"
            ? [Item("a01"), Item("a02"), SourceItem.Failed("broken", "invalid")]
            : [Item("b01")]);
        var fixture = new FakeBoard(FixtureOfferSource.KindName, _ => [Item("f01")]);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var b = await store.AddAsync("Board B display canary", OfferSource.RssKind, "https://b.example.test/", "filter-b-canary", true, CancellationToken.None);
        var a = await store.AddAsync("Board A display canary", OfferSource.RssKind, "https://a.example.test/", "filter-a-canary", true, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
        using var host = BuildHost(database, time, logs, [board, fixture]);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Equal(["https://a.example.test/"], board.Fetches.Select(s => s.Url));
        var fetched = Assert.Single(board.Fetches);
        Assert.Equal((a.Kind, a.Filter), (fetched.Kind, fetched.Filter));
        Assert.Empty(fixture.Fetches);
        var row = await FindAsync(database, a.Id);
        Assert.Equal(Start + RunNowService.PollInterval, row.LastRunAt);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, row.LastStatus);
        Assert.Equal(2, row.OffersRead);
        Assert.Null(row.FailureReason);
        Assert.Null((await FindAsync(database, b.Id)).LastRunAt);
        Assert.Null(await LastRunStartedAsync(database));

        // AC11: the source keeps the alias it has in a scheduled run (second enabled source: managed-2); no name, URL or filter.
        Assert.Contains(logs.Entries, e => e.Category == typeof(IngestionJob).FullName
            && e.State.Any(p => p.Key == "Source" && Equals(p.Value, "managed-2")));
        foreach (var marker in new[] { "display canary", "a.example.test", "filter-a-canary", "filter-b-canary" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- AC7: a failed fetch shows on the row and runs no later stage ---------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFetchFailureRecordsSourceFailedWithTheOffersStoredRunsNoLaterStageAndClearsTheRequest()
    {
        var database = await ShortTimeoutDatabaseAsync();
        static IEnumerable<SourceItem> Fetch(OfferSourceSettings _)
        {
            yield return Item("a01");
            throw new InvalidOperationException("synthetic adapter failure");
        }

        var board = new FakeBoard(OfferSource.RssKind, Fetch);
        var time = new PollClock(Start);
        var extraction = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}"));
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var a = await store.AddAsync("Board A", OfferSource.RssKind, "https://a.example.test/", null, true, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], extraction);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        var row = await FindAsync(database, a.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, "source_failed", 1), (row.LastStatus, row.FailureReason, row.OffersRead));
        Assert.Equal(Start + RunNowService.PollInterval, row.LastRunAt);
        Assert.Empty(extraction.Calls);
        Assert.Equal(0, await context.OfferExtractions.CountAsync());
    }

    // ---- #355: a failed fetch records the fetcher's reason code, not the generic one --------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(OfferSource.RssKind, SourceFetchFailedException.Reasons.ResponseTooLarge)]
    [InlineData(OfferSource.RssKind, SourceFetchFailedException.Reasons.Timeout)]
    public async Task AFetcherFailureRecordsTheFetchersReasonCodeOnTheRowAndLogsOnlyTheAliasAndReason(string kind, string reason)
    {
        var database = await ShortTimeoutDatabaseAsync();
        IEnumerable<SourceItem> Fetch(OfferSourceSettings _) => throw new SourceFetchFailedException(reason);

        var board = new FakeBoard(kind, Fetch);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var extraction = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}"));
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var a = await store.AddAsync("Board A display canary", kind, "https://a.example.test/", null, true, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
        using var host = BuildHost(database, time, logs, [board], extraction);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        var row = await FindAsync(database, a.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, reason), (row.LastStatus, row.FailureReason));
        Assert.Empty(extraction.Calls);
        Assert.Equal(0, await context.OfferExtractions.CountAsync());
        Assert.Contains(logs.Entries, e => e.Template == "Ingestion source {Source} failed: {Reason}"
            && e.State.Any(p => p.Key == "Source" && Equals(p.Value, "managed-1"))
            && e.State.Any(p => p.Key == "Reason" && Equals(p.Value, reason)));
        Assert.DoesNotContain(logs.Entries, e => e.Template?.Contains("goes on without source", StringComparison.Ordinal) == true);
        foreach (var marker in new[] { "display canary", "a.example.test" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- AC8: a paused scheduler ends the request as failed with a fixed reason ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhileTheSchedulerIsPausedARequestIsRecordedAsSchedulerPausedWithoutFetchingAndCleared()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.RssKind, _ => [Item("a01")]);
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: false);
        var time = new PollClock(Start);
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var a = await store.AddAsync("Board A", OfferSource.RssKind, "https://a.example.test/", null, true, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], pipeline: pipeline);
        await host.Services.GetRequiredService<IPipelineRunGate>().SetPausedAsync(true, CancellationToken.None);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Empty(pipeline.Calls);
        Assert.Empty(board.Fetches);
        var row = await FindAsync(database, a.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, RunNowService.SchedulerPausedReason, 0), (row.LastStatus, row.FailureReason, row.OffersRead));
        Assert.Equal("scheduler_paused", row.FailureReason);
        Assert.Equal(Start + RunNowService.PollInterval, row.LastRunAt);
        Assert.Null(await LastRunStartedAsync(database));
    }

    // ---- AC10: a replaced source keeps its request; a disabled one is cleared without a fetch -----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASourceReplacedDuringItsRunNowGetsNoResultUnderTheNewKeyAndKeepsItsRequest()
    {
        var database = await ShortTimeoutDatabaseAsync();
        long id = 0;
        var board = new FakeBoard(OfferSource.RssKind, settings =>
        {
            // The owner replaces the source's URL while it is being fetched: it gets a new archive key.
            using var context = PostgresContainerFixture.NewContext(database);
            Assert.True(new OfferSourceStore(context).EditAsync(id, "Board A", OfferSource.RssKind, "https://replaced.example.test/", null, true, CancellationToken.None)
                .GetAwaiter().GetResult());
            return [];
        });
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            var store = new OfferSourceStore(context);
            id = (await store.AddAsync("Board A", OfferSource.RssKind, "https://a.example.test/", null, true, CancellationToken.None)).Id;
            Assert.True(await store.RequestRunAsync(id, CancellationToken.None));
        }

        using var host = BuildHost(database, time, logs, [board]);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(() => Task.FromResult(logs.Entries.Any(IsFinished)), "the run-now never finished");
        await host.StopAsync();

        var row = await FindAsync(database, id);
        Assert.Equal("https://replaced.example.test/", row.Url);
        Assert.NotNull(row.RunRequestedAt);
        Assert.Null(row.LastRunAt);
        Assert.Null(row.LastStatus);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequestForADisabledSourceIsClearedWithoutAFetchAndLeavesItsLastResult()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.RssKind, _ => [Item("a01")]);
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: false);
        var time = new PollClock(Start);
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var a = await store.AddAsync("Board A", OfferSource.RssKind, "https://a.example.test/", null, false, CancellationToken.None);
        var previous = new OfferSourceFetchResult(Start.AddDays(-1), OfferSourceFetchStatus.Succeeded, 4, null);
        await store.RecordFetchResultAsync(a.ArchiveKey, previous, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Empty(pipeline.Calls);
        Assert.Empty(board.Fetches);
        var row = await FindAsync(database, a.Id);
        Assert.Equal(previous, new OfferSourceFetchResult(row.LastRunAt.GetValueOrDefault(), row.LastStatus.GetValueOrDefault(), row.OffersRead.GetValueOrDefault(), row.FailureReason));
    }

    // ---- #365 AC4 / AC5: a request on a retired kind is cleared without a run ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequestForAJustJoinItSourceIsClearedWithoutARunOrFetchAndLeavesItsLastResult()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.JustJoinItKind, _ => [Item("a01")]);
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: false);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var legacy = await store.AddAsync("Legacy display canary", OfferSource.JustJoinItKind, "https://legacy.example.test/", "filter-legacy-canary", true, CancellationToken.None);
        var previous = new OfferSourceFetchResult(Start.AddDays(-1), OfferSourceFetchStatus.Succeeded, 4, null);
        await store.RecordFetchResultAsync(legacy.ArchiveKey, previous, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(legacy.Id, CancellationToken.None));
        using var host = BuildHost(database, time, logs, [board], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, legacy.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Empty(pipeline.Calls);
        Assert.Empty(board.Fetches);
        var row = await FindAsync(database, legacy.Id);
        Assert.Equal(previous, new OfferSourceFetchResult(row.LastRunAt.GetValueOrDefault(), row.LastStatus.GetValueOrDefault(), row.OffersRead.GetValueOrDefault(), row.FailureReason));
        var entry = Assert.Single(logs.Entries, e => e.Category == typeof(RunNowService).FullName && e.Level == LogLevel.Information);
        Assert.Contains(entry.State, p => p.Key == "SourceId" && Equals(p.Value, legacy.Id));
        var runNowLogs = logs.Entries.Where(e => e.Category == typeof(RunNowService).FullName).Select(e => e.Message + string.Join(' ', e.State.Select(p => p.Value)));
        foreach (var marker in new[] { "display canary", "legacy.example.test", "filter-legacy-canary", legacy.ArchiveKey })
        {
            Assert.DoesNotContain(runNowLogs, text => text.Contains(marker, StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhileTheSchedulerIsPausedARequestForANoFluffJobsSourceIsClearedWithoutRecordingSchedulerPaused()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.NoFluffJobsKind, _ => [Item("a01")]);
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: false);
        var time = new PollClock(Start);
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var legacy = await store.AddAsync("Legacy", OfferSource.NoFluffJobsKind, "https://legacy.example.test/", null, true, CancellationToken.None);
        var previous = new OfferSourceFetchResult(Start.AddDays(-1), OfferSourceFetchStatus.Succeeded, 3, null);
        await store.RecordFetchResultAsync(legacy.ArchiveKey, previous, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(legacy.Id, CancellationToken.None));
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], pipeline: pipeline);
        await host.Services.GetRequiredService<IPipelineRunGate>().SetPausedAsync(true, CancellationToken.None);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, legacy.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Empty(pipeline.Calls);
        Assert.Empty(board.Fetches);
        var row = await FindAsync(database, legacy.Id);
        Assert.NotEqual(RunNowService.SchedulerPausedReason, row.FailureReason);
        Assert.Equal(previous, new OfferSourceFetchResult(row.LastRunAt.GetValueOrDefault(), row.LastStatus.GetValueOrDefault(), row.OffersRead.GetValueOrDefault(), row.FailureReason));
    }

    // ---- AC6: a run-now waits for another run's lock, past the CommandTimeout -------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowWaitsPastTheCommandTimeoutWhileAnotherRunHoldsTheLockAndStartsOnlyAfterItEnds()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var events = new ConcurrentQueue<string>();
        var pipeline = new BlockingPipeline("runnow", events, block: false);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var a = await AddRequestedAsync(database);
        var holder = await HoldLockAsync(database);
        using var host = BuildHost(database, time, logs, [], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await Task.Delay(LongerThanCommandTimeout);

        Assert.Empty(pipeline.Calls);
        events.Enqueue("holder:end");
        await holder.DisposeAsync();
        await WaitFor(() => Task.FromResult(!pipeline.Calls.IsEmpty), "the run-now never started after the lock was released");
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Equal(["holder:end", "runnow:start", "runnow:end"], events);
        var options = Assert.Single(pipeline.Options);
        Assert.True(options.Preview);
        Assert.Equal(a.ArchiveKey, options.ManagedSourceKey);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StoppingTheHostEndsARunNowsWaitForTheLockWithoutCallingThePipeline()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: false);
        var time = new PollClock(Start);
        var a = await AddRequestedAsync(database);
        var holder = await HoldLockAsync(database);
        try
        {
            using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline);
            await host.StartAsync();
            await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);
            time.Advance(RunNowService.PollInterval);
            await Task.Delay(LongerThanCommandTimeout);

            var stopwatch = Stopwatch.StartNew();
            await host.StopAsync().WaitAsync(WaitLimit);

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), "the lock wait did not end with the host");
            Assert.Empty(pipeline.Calls);
            Assert.NotNull((await FindAsync(database, a.Id)).RunRequestedAt);
        }
        finally
        {
            await holder.DisposeAsync();
        }
    }

    // ---- #356 AC3 / AC4 / AC8: a run-now that outlasts its timeout ends Failed and releases the lock ---------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowPastItsTimeoutIsCancelledRecordedAsRunNowTimeoutClearedAndTheNextRequestRuns()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var timeout = TimeSpan.FromMinutes(5);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var firstToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new DelegatePipeline(async (call, token) =>
        {
            if (call == 1)
            {
                firstToken.TrySetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        });
        OfferSource a;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            a = await new OfferSourceStore(context).AddAsync("Board A display canary", OfferSource.RssKind, "https://a.example.test/", "filter-a-canary", true, CancellationToken.None);
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        using var host = BuildHost(database, time, logs, [], pipeline: pipeline, settings: new() { ["Pipeline:RunNow:Timeout"] = "00:05:00" });
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        var token = await firstToken.Task.WaitAsync(WaitLimit);
        Assert.False(token.IsCancellationRequested);
        time.Advance(timeout);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the timed-out request was never cleared");

        Assert.True(token.IsCancellationRequested);
        var row = await FindAsync(database, a.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, "run_now_timeout", 0), (row.LastStatus, row.FailureReason, row.OffersRead));
        Assert.Equal(RunNowService.RunNowTimeoutReason, row.FailureReason);
        Assert.Equal(Start + RunNowService.PollInterval + timeout, row.LastRunAt);

        // AC4: the lock was released, so the next request runs its pipeline to the end.
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        // The next poll's delay starts once the last run-now has ended: wait for that timer, then fire it.
        await time.WaitForPollTimerAsync(2).WaitAsync(WaitLimit);
        time.Advance(RunNowService.PollInterval);
        await WaitFor(() => Task.FromResult(pipeline.Finished == 1), "the next run-now never finished");
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the next request was never cleared");
        await host.StopAsync();

        // AC8: the failed line carries the id, the duration and the reason code only.
        var failed = Assert.Single(logs.Entries, e => IsFromRunNow(e) && e.Message.Contains("failed", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Error, failed.Level);
        Assert.Equal(a.Id, Convert.ToInt64(State(failed, "SourceId"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(300_000L, Convert.ToInt64(State(failed, "DurationMs"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("run_now_timeout", State(failed, "Reason"));
        foreach (var marker in new[] { "display canary", "a.example.test", "filter-a-canary" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- #356 AC5 / AC8: a pipeline that throws ends Failed with run_now_failed, logged once -----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APipelineThatThrowsRecordsRunNowFailedClearsTheRequestLogsOneFailedLineAndPollingGoesOn()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var pipeline = new DelegatePipeline((call, _) => call == 1
            ? throw new InvalidOperationException("exception message canary")
            : Task.CompletedTask);
        OfferSource a;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            a = await new OfferSourceStore(context).AddAsync("Board A display canary", OfferSource.RssKind, "https://a.example.test/", "filter-a-canary", true, CancellationToken.None);
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        using var host = BuildHost(database, time, logs, [], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the failed request was never cleared");
        var row = await FindAsync(database, a.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, "run_now_failed", 0), (row.LastStatus, row.FailureReason, row.OffersRead));
        Assert.Equal(RunNowService.RunNowFailedReason, row.FailureReason);

        // The service keeps polling: a later request runs.
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        // The next poll's delay starts once the last run-now has ended: wait for that timer, then fire it.
        await time.WaitForPollTimerAsync(2).WaitAsync(WaitLimit);
        time.Advance(RunNowService.PollInterval);
        await WaitFor(() => Task.FromResult(pipeline.Finished == 1), "the service stopped polling after the failure");
        await host.StopAsync();

        var failed = Assert.Single(logs.Entries, e => IsFromRunNow(e) && e.Level == LogLevel.Error);
        Assert.Contains("failed", failed.Message, StringComparison.Ordinal);
        Assert.Equal(a.Id, Convert.ToInt64(State(failed, "SourceId"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(State(failed, "DurationMs"));
        Assert.Equal("run_now_failed", State(failed, "Reason"));
        Assert.Equal(nameof(InvalidOperationException), State(failed, "ExceptionType"));
        foreach (var marker in new[] { "exception message canary", "display canary", "a.example.test", "filter-a-canary" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- #356 AC6: a run-now that succeeds logs started and finished with its duration -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASuccessfulRunNowLogsStartedThenFinishedWithItsDurationAndRecordsNoRunNowReason()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var pipeline = new DelegatePipeline((_, _) =>
        {
            time.Advance(TimeSpan.FromSeconds(3));
            return Task.CompletedTask;
        });
        var a = await AddRequestedAsync(database);
        using var host = BuildHost(database, time, logs, [], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        var entries = logs.Entries.Where(e => IsFromRunNow(e) && e.Level == LogLevel.Information).ToList();
        var started = Assert.Single(entries, e => e.Message.Contains("started", StringComparison.Ordinal));
        var finished = Assert.Single(entries, IsFinished);
        Assert.True(entries.IndexOf(started) < entries.IndexOf(finished), "'started' was not logged before 'finished'");
        Assert.Equal(a.Id, Convert.ToInt64(State(started, "SourceId"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(a.Id, Convert.ToInt64(State(finished, "SourceId"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(3_000L, Convert.ToInt64(State(finished, "DurationMs"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(State(finished, "CostUsd"));
        var row = await FindAsync(database, a.Id);
        Assert.Null(row.LastStatus);
        Assert.Null(row.FailureReason);
    }

    // ---- #356 AC7: stopping the worker during a run keeps the request ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StoppingTheHostDuringARunNowKeepsTheRequestAndRecordsNoRunNowResult()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: true);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var a = await AddRequestedAsync(database);
        using var host = BuildHost(database, time, logs, [], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);
        time.Advance(RunNowService.PollInterval);
        await WaitFor(() => Task.FromResult(!pipeline.Calls.IsEmpty), "the run-now never started");

        await host.StopAsync().WaitAsync(WaitLimit);

        var row = await FindAsync(database, a.Id);
        Assert.NotNull(row.RunRequestedAt);
        Assert.Null(row.LastStatus);
        Assert.Null(row.FailureReason);
        Assert.DoesNotContain(logs.Entries, e => IsFromRunNow(e) && e.Level >= LogLevel.Error);
    }

    // ---- #369 AC5 / AC6: the row shows 'processing' during extraction and no stage after the run-now ----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DuringARunNowsExtractionTheRowShowsProcessingWithItsFinalCountsAndAfterItNoActiveStage()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.RssKind, _ => [Item("a01"), Item("a02"), SourceItem.Failed("broken", "invalid")]);
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var extraction = new BlockingChatClient();
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var a = await store.AddAsync("Board A display canary", OfferSource.RssKind, "https://a.example.test/", "filter-a-canary", true, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
        using var host = BuildHost(database, time, logs, [board], extraction);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await extraction.Entered.Task.WaitAsync(WaitLimit);
        var during = await FindAsync(database, a.Id);
        extraction.Release();
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Equal(OfferSource.RunStageProcessing, during.RunStage);
        Assert.Equal((0, 3, 2, 2), (during.PagesScanned, during.OffersScanned, during.OffersSaved, during.OffersRead));
        var after = await FindAsync(database, a.Id);
        Assert.Null(after.RunStage);
        Assert.Equal((0, 3, 2, 2), (after.PagesScanned, after.OffersScanned, after.OffersSaved, after.OffersRead));
        Assert.Equal(OfferSourceFetchStatus.Succeeded, after.LastStatus);
        foreach (var marker in new[] { "display canary", "a.example.test", "filter-a-canary", "synthetic-a0" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- #369 AC7: a run-now that throws or times out ends with no active stage and keeps its counts --------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunNowThatThrowsOrTimesOutEndsWithNoActiveStageAndKeepsTheCountsWrittenBeforeTheFailure(bool timesOut)
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new PollClock(Start);
        var logs = new CollectingLoggerProvider();
        var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OfferSource a;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            a = await new OfferSourceStore(context).AddAsync("Board A display canary", OfferSource.RssKind, "https://a.example.test/", "filter-a-canary", true, CancellationToken.None);
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        var pipeline = new DelegatePipeline(async (_, token) =>
        {
            // What ingestion writes before the later stages: progress, then the result with next stage 'processing'.
            await SeedIngestedAsync(database, a.ArchiveKey, time.GetUtcNow());
            processing.TrySetResult();
            if (timesOut)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            throw new InvalidOperationException("exception message canary");
        });
        using var host = BuildHost(database, time, logs, [], pipeline: pipeline, settings: new() { ["Pipeline:RunNow:Timeout"] = "00:05:00" });
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await processing.Task.WaitAsync(WaitLimit);
        Assert.Equal(OfferSource.RunStageProcessing, (await FindAsync(database, a.Id)).RunStage);
        if (timesOut)
        {
            time.Advance(TimeSpan.FromMinutes(5));
        }

        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the failed request was never cleared");
        await host.StopAsync();

        var row = await FindAsync(database, a.Id);
        Assert.Equal(timesOut ? RunNowService.RunNowTimeoutReason : RunNowService.RunNowFailedReason, row.FailureReason);
        Assert.Null(row.RunStage);
        Assert.Equal((4, 7, 5), (row.PagesScanned, row.OffersScanned, row.OffersSaved));
        foreach (var marker in new[] { "exception message canary", "display canary", "a.example.test", "filter-a-canary" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- #369 AC8: a timed-out run-now can't clear the stage of the next run of the same source -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowRequestedRightAfterATimedOutOneKeepsItsActiveStageWhileItRuns()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new PollClock(Start);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OfferSource a;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            a = await new OfferSourceStore(context).AddAsync("Board A", OfferSource.RssKind, "https://a.example.test/", null, true, CancellationToken.None);
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        var pipeline = new DelegatePipeline(async (call, token) =>
        {
            await using var context = PostgresContainerFixture.NewContext(database);
            Assert.True(await new OfferSourceStore(context).StartRunAsync(a.ArchiveKey, time.GetUtcNow().ToUniversalTime(), CancellationToken.None));
            if (call == 1)
            {
                firstStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            secondStarted.TrySetResult();
            await releaseSecond.Task.WaitAsync(token);
        });
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline, settings: new() { ["Pipeline:RunNow:Timeout"] = "00:05:00" });
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await firstStarted.Task.WaitAsync(WaitLimit);
        time.Advance(TimeSpan.FromMinutes(5));
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the timed-out request was never cleared");
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(a.Id, CancellationToken.None));
        }

        await time.WaitForPollTimerAsync(2).WaitAsync(WaitLimit);
        time.Advance(RunNowService.PollInterval);
        await WaitFor(() => Task.FromResult(secondStarted.Task.IsCompleted), "the second run-now never started");
        await Task.Delay(Settle);
        var during = await FindAsync(database, a.Id);
        releaseSecond.TrySetResult();
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the second request was never cleared");
        await host.StopAsync();

        Assert.Equal(OfferSource.RunStageIngestion, during.RunStage);
        Assert.Null((await FindAsync(database, a.Id)).RunStage);
    }

    // ---- #372 AC6 / AC11: a cancelled run-now stops, ends run_cancelled and the next source still runs ----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACancelledRunNowIsStoppedRecordedAsRunCancelledAndTheNextRequestedSourceStillRuns()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        var aToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        OfferSource a;
        OfferSource b;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            var store = new OfferSourceStore(context);
            a = await store.AddAsync("Board A display canary", OfferSource.RssKind, "https://a.example.test/", "filter-a-canary", true, CancellationToken.None);
            b = await store.AddAsync("Board B display canary", OfferSource.RssKind, "https://b.example.test/", null, true, CancellationToken.None);
            Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
            await Task.Delay(TimeSpan.FromMilliseconds(5));
            Assert.True(await store.RequestRunAsync(b.Id, CancellationToken.None));
        }

        var keys = new ConcurrentQueue<string?>();
        var pipeline = new DelegatePipelineWithOptions(async (options, token) =>
        {
            keys.Enqueue(options.ManagedSourceKey);
            if (options.ManagedSourceKey == a.ArchiveKey)
            {
                await using (var context = PostgresContainerFixture.NewContext(database))
                {
                    Assert.True(await new OfferSourceStore(context).StartRunAsync(a.ArchiveKey, time.GetUtcNow().ToUniversalTime(), CancellationToken.None));
                }

                aToken.TrySetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        });
        using var host = BuildHost(database, time, logs, [], pipeline: pipeline);
        await host.StartAsync();
        await Task.Delay(Settle);

        time.Advance(RunNowService.PollInterval);
        var token = await aToken.Task.WaitAsync(WaitLimit);
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).ResetRunAsync(a.Id, CancellationToken.None));
        }

        Assert.False(token.IsCancellationRequested);
        time.Advance(RunNowService.CancelCheckInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).FailureReason == RunNowService.RunCancelledReason, "the cancelled run was never recorded");
        await WaitFor(async () => (await FindAsync(database, b.Id)).RunRequestedAt is null, "B's request was never cleared");
        await host.StopAsync();

        Assert.True(token.IsCancellationRequested);
        var row = await FindAsync(database, a.Id);
        Assert.Equal("run_cancelled", RunNowService.RunCancelledReason);
        Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
        Assert.Null(row.RunStage);
        Assert.Null(row.RunRequestedAt);
        Assert.Equal([a.ArchiveKey, b.ArchiveKey], keys);
        Assert.Equal(1, pipeline.Finished);
        foreach (var marker in new[] { "display canary", "a.example.test", "b.example.test", "filter-a-canary" })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- #372 AC7: a cancel while the stage is 'processing' overrides the fetch result and keeps OffersSaved ------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACancelDuringProcessingRecordsRunCancelledAndKeepsTheOffersSavedByIngestion()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = await AddRequestedAsync(database);
        var pipeline = new DelegatePipeline(async (_, token) =>
        {
            await SeedIngestedAsync(database, a.ArchiveKey, time.GetUtcNow());
            processing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline);
        await host.StartAsync();
        await Task.Delay(Settle);

        time.Advance(RunNowService.PollInterval);
        await processing.Task.WaitAsync(WaitLimit);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, (await FindAsync(database, a.Id)).LastStatus);
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            // The board's reset clears the request; this row's stage is cleared as well.
            Assert.True(await new OfferSourceStore(context).ResetRunAsync(a.Id, CancellationToken.None));
        }

        time.Advance(RunNowService.CancelCheckInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).FailureReason == RunNowService.RunCancelledReason, "the cancel was never recorded");
        await host.StopAsync();

        var row = await FindAsync(database, a.Id);
        Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
        Assert.Equal(5, row.OffersSaved);
        Assert.Null(row.RunStage);
    }

    // ---- #372 AC8: an uncancelled run-now passes ingestion and 'processing' and is never cancelled by the watcher ------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUncancelledRunNowStaysInProcessingAcrossSeveralCancelChecksAndCompletesSucceeded()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.RssKind, _ => [Item("a01"), Item("a02")]);
        var time = new FakeTimeProvider(Start);
        var extraction = new BlockingChatClient();
        var a = await AddRequestedAsync(database);
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], extraction);
        await host.StartAsync();
        await Task.Delay(Settle);

        time.Advance(RunNowService.PollInterval);
        await extraction.Entered.Task.WaitAsync(WaitLimit);
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(Settle);
            time.Advance(RunNowService.CancelCheckInterval);
        }

        await Task.Delay(Settle);
        var during = await FindAsync(database, a.Id);
        extraction.Release();
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        Assert.Equal(OfferSource.RunStageProcessing, during.RunStage);
        var row = await FindAsync(database, a.Id);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, row.LastStatus);
        Assert.Null(row.FailureReason);
        Assert.Null(row.RunStage);
        Assert.Null(row.RunRequestedAt);
    }

    // ---- #372 AC9: a request cancelled while it waits for the lock never runs ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequestCancelledWhileWaitingForTheLockNeverRunsAndRecordsNothing()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var pipeline = new BlockingPipeline("runnow", new ConcurrentQueue<string>(), block: false);
        var time = new FakeTimeProvider(Start);
        var a = await AddRequestedAsync(database);
        var holder = await HoldLockAsync(database);
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline);
        await host.StartAsync();
        await Task.Delay(Settle);

        time.Advance(RunNowService.PollInterval);
        await Task.Delay(LongerThanCommandTimeout);
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).ResetRunAsync(a.Id, CancellationToken.None));
        }

        await holder.DisposeAsync();
        await Task.Delay(LongerThanCommandTimeout);
        await host.StopAsync();

        Assert.Empty(pipeline.Calls);
        var row = await FindAsync(database, a.Id);
        Assert.Null(row.LastRunAt);
        Assert.Null(row.LastStatus);
        Assert.Null(row.RunRequestedAt);
    }

    // ---- #372 AC10: cancel then 'Run again' keeps the newer request, which runs with its own stage -----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAgainRightAfterACancelKeepsTheNewerRequestWhichRunsLaterWithItsOwnStage()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = await AddRequestedAsync(database);
        var pipeline = new DelegatePipeline(async (call, token) =>
        {
            await using (var context = PostgresContainerFixture.NewContext(database))
            {
                Assert.True(await new OfferSourceStore(context).StartRunAsync(a.ArchiveKey, time.GetUtcNow().ToUniversalTime(), CancellationToken.None));
            }

            if (call == 1)
            {
                firstStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            secondStarted.TrySetResult();
            await releaseSecond.Task.WaitAsync(token);
        });
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline);
        await host.StartAsync();
        await Task.Delay(Settle);

        time.Advance(RunNowService.PollInterval);
        await firstStarted.Task.WaitAsync(WaitLimit);
        DateTimeOffset? newer;
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ResetRunAsync(a.Id, CancellationToken.None));
            Assert.True(await store.RequestRunAsync(a.Id, CancellationToken.None));
            newer = (await store.FindAsync(a.Id, CancellationToken.None))!.RunRequestedAt;
        }

        Assert.NotNull(newer);
        time.Advance(RunNowService.CancelCheckInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).FailureReason == RunNowService.RunCancelledReason, "the first run was never recorded as cancelled");
        await Task.Delay(Settle);
        Assert.Equal(newer, (await FindAsync(database, a.Id)).RunRequestedAt);

        await WaitFor(() =>
        {
            time.Advance(RunNowService.PollInterval);
            return Task.FromResult(secondStarted.Task.IsCompleted);
        }, "the second run-now never started");
        await Task.Delay(Settle);
        var during = await FindAsync(database, a.Id);
        releaseSecond.TrySetResult();
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the second request was never cleared");
        await host.StopAsync();

        Assert.Equal(OfferSource.RunStageIngestion, during.RunStage);
        Assert.Null((await FindAsync(database, a.Id)).RunStage);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    // ---- #424 AC8 / AC9: a run-now whose extraction stopped early ends Failed with extraction_stopped -------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunNowWhoseExtractionKeepsAnsweringEmptyStopsAfterTenOffersAndRecordsExtractionStopped()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var board = new FakeBoard(OfferSource.RssKind, _ => Enumerable.Range(1, 30).Select(i => Item($"s{i:D2}")));
        var extraction = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(""));
        var time = new PollClock(Start);
        var a = await AddRequestedAsync(database);
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [board], extraction);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        var calledOffers = extraction.Calls
            .Select(c => c.Messages.Last(m => m.Role == ChatRole.User).Text)
            .Distinct(StringComparer.Ordinal)
            .Count();
        Assert.Equal(10, calledOffers);
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            var raw = await context.RawOffers.Where(r => r.Source == a.ArchiveKey).Select(r => r.Id).ToListAsync();
            Assert.Equal(30, raw.Count);
            var extracted = await context.OfferExtractions.CountAsync(e => raw.Contains(e.RawOfferId));
            Assert.Equal(10, extracted);
        }

        var row = await FindAsync(database, a.Id);
        Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
        Assert.Equal(DailyPipeline.ExtractionStoppedReason, row.FailureReason);
        Assert.Equal(30, row.OffersSaved);
        Assert.Equal(30, row.OffersRead);
        Assert.Null(row.RunStage);
        Assert.Null(row.RunRequestedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASummaryWithAnExtractionStopRecordsExtractionStoppedKeepsTheOffersSavedAndClearsTheRequest()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new PollClock(Start);
        var a = await AddRequestedAsync(database);
        var pipeline = new DelegatePipeline(
            async (_, _) => await SeedIngestedAsync(database, a.ArchiveKey, time.GetUtcNow()),
            new ExtractionStop("answer_empty", [a.ArchiveKey]));
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline);
        await host.StartAsync();
        await time.WaitForPollTimerAsync(1).WaitAsync(WaitLimit);

        time.Advance(RunNowService.PollInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).RunRequestedAt is null, "the request was never cleared");
        await host.StopAsync();

        var row = await FindAsync(database, a.Id);
        Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
        Assert.Equal(DailyPipeline.ExtractionStoppedReason, row.FailureReason);
        Assert.Equal((6, 5), (row.OffersRead, row.OffersSaved));
        Assert.Null(row.RunStage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACancelledRunNowWhoseExtractionAlsoStoppedIsRecordedAsRunCancelled()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = await AddRequestedAsync(database);
        var pipeline = new DelegatePipeline(
            async (_, token) =>
            {
                await SeedIngestedAsync(database, a.ArchiveKey, time.GetUtcNow());
                processing.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    // The extraction stopped and the pipeline returns a summary, after the owner's cancel.
                }
            },
            new ExtractionStop("answer_empty", [a.ArchiveKey]));
        using var host = BuildHost(database, time, new CollectingLoggerProvider(), [], pipeline: pipeline);
        await host.StartAsync();
        await Task.Delay(Settle);

        time.Advance(RunNowService.PollInterval);
        await processing.Task.WaitAsync(WaitLimit);
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.True(await new OfferSourceStore(context).ResetRunAsync(a.Id, CancellationToken.None));
        }

        time.Advance(RunNowService.CancelCheckInterval);
        await WaitFor(async () => (await FindAsync(database, a.Id)).FailureReason == RunNowService.RunCancelledReason, "the cancel was never recorded");
        await WaitFor(() => Task.FromResult(pipeline.Finished == 1), "the pipeline never returned");
        await host.StopAsync();

        var row = await FindAsync(database, a.Id);
        Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
        Assert.Equal(RunNowService.RunCancelledReason, row.FailureReason);
    }

    private static bool IsFromRunNow(CapturedLogEntry entry) => entry.Category == typeof(RunNowService).FullName;

    private static object? State(CapturedLogEntry entry, string key) => entry.State.FirstOrDefault(p => p.Key == key).Value;

    private static bool IsFinished(CapturedLogEntry entry) =>
        entry.Category == typeof(RunNowService).FullName && entry.Message.Contains("finished", StringComparison.Ordinal);

    private static SourceItem Item(string id) => SourceItem.Fetched(new SourceOffer(id,
        $$"""{"externalId":"{{id}}","url":"https://example.test/offers/{{id}}","content":"Synthetic offer synthetic-{{id}}"}"""));

    private async Task<string> ShortTimeoutDatabaseAsync()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        return new NpgsqlConnectionStringBuilder(database) { CommandTimeout = 1 }.ConnectionString;
    }

    /// <summary>Writes what ingestion leaves on a run-now's row: 4 pages, 7 offers scanned, 5 saved, stage 'processing'.</summary>
    private static async Task SeedIngestedAsync(string database, string archiveKey, DateTimeOffset now)
    {
        now = now.ToUniversalTime();
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        Assert.True(await store.StartRunAsync(archiveKey, now, CancellationToken.None));
        Assert.True(await store.ReportProgressAsync(archiveKey, OfferSource.RunStageListing, 4, null, 7, now, CancellationToken.None));
        await store.RecordFetchResultAsync(archiveKey, new OfferSourceFetchResult(now, OfferSourceFetchStatus.Succeeded, 6, null) { OffersSaved = 5 },
            OfferSource.RunStageProcessing, CancellationToken.None);
    }

    private static async Task<OfferSource> AddRequestedAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync("Board A", OfferSource.RssKind, "https://a.example.test/", null, true, CancellationToken.None);
        Assert.True(await store.RequestRunAsync(source.Id, CancellationToken.None));
        return source;
    }

    private static async Task<OfferSource> FindAsync(string database, long id)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return Assert.IsType<OfferSource>(await new OfferSourceStore(context).FindAsync(id, CancellationToken.None));
    }

    private static async Task<DateTimeOffset?> LastRunStartedAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.PipelineSchedulers.Where(s => s.Id == 1).Select(s => s.LastRunStartedAt).SingleOrDefaultAsync();
    }

    /// <summary>Takes the run lock on a session of its own, as another run would; unpooled, so disposing ends the session.</summary>
    private static async Task<IAsyncDisposable> HoldLockAsync(string database)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(database) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection))
        {
            command.Parameters.AddWithValue("key", PostgresPipelineRunGate.LockKey);
            await command.ExecuteNonQueryAsync();
        }

        return connection;
    }

    /// <summary>
    /// The real worker host (scheduler and run-now service) on <paramref name="database"/>, with a fake clock, the
    /// Fixture source enabled, <paramref name="factories"/> in place of the shipped adapters and, unless one is given, the
    /// real pipeline with a scripted extraction client.
    /// </summary>
    private static IHost BuildHost(
        string database, TimeProvider time, CollectingLoggerProvider logs, IReadOnlyList<IOfferSourceFactory> factories,
        IChatClient? extraction = null, IDailyPipeline? pipeline = null, Dictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            ["Pipeline:RunAt"] = "06:00:00",
            ["Pipeline:TimeZone"] = "Europe/Warsaw",
            ["Ingestion:Sources:fixture:Enabled"] = "true",
            ["Ingestion:Sources:fixture:Directory"] = AppContext.BaseDirectory,
        };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(values));
        builder.Services.AddSingleton(time);
        builder.Services.RemoveAll<IOfferSourceFactory>();
        foreach (var factory in factories)
        {
            builder.Services.AddSingleton(factory);
        }

        builder.Services.AddKeyedSingleton(LlmSteps.Extraction, extraction ?? new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}")));
        if (pipeline is not null)
        {
            builder.Services.AddSingleton(pipeline);
        }

        configureServices?.Invoke(builder.Services);
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    private static async Task WaitFor(Func<Task<bool>> condition, string message)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(stopwatch.Elapsed < WaitLimit, message);
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    /// <summary>
    /// A fake clock that counts the run-now service's poll timers as they are created: one-shot timers due in
    /// <see cref="RunNowService.PollInterval"/>. The heartbeat's periodic timer has the same due time but a period, and
    /// the scheduler's delay until RunAt, the run-now timeout and the CV tailoring poll have other due times.
    /// </summary>
    private sealed class PollClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, TaskCompletionSource> _waiters = [];
        private int _pollTimers;

        /// <summary>Completes once the <paramref name="count"/>-th poll timer has been created, at once if it already was.</summary>
        public Task WaitForPollTimerAsync(int count)
        {
            lock (_gate)
            {
                if (_pollTimers >= count)
                {
                    return Task.CompletedTask;
                }

                if (!_waiters.TryGetValue(count, out var waiter))
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters[count] = waiter;
                }

                return waiter.Task;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == RunNowService.PollInterval && period == Timeout.InfiniteTimeSpan)
            {
                lock (_gate)
                {
                    _pollTimers++;
                    if (_waiters.Remove(_pollTimers, out var waiter))
                    {
                        waiter.TrySetResult();
                    }
                }
            }

            return timer;
        }
    }

    /// <summary>A source factory whose adapters record their settings and yield the scripted items.</summary>
    private sealed class FakeBoard(string kind, Func<OfferSourceSettings, IEnumerable<SourceItem>> read) : IOfferSourceFactory
    {
        private readonly ConcurrentQueue<OfferSourceSettings> _fetches = new();

        public string Kind => kind;

        public IReadOnlyList<OfferSourceSettings> Fetches => [.. _fetches];

        public IOfferSource Create(OfferSourceSettings settings) => new Adapter(settings, this);

        private sealed class Adapter(OfferSourceSettings settings, FakeBoard owner) : IOfferSource
        {
            public OfferSourceSettings Settings => settings;

            public IAsyncEnumerable<SourceItem> FetchAsync(CancellationToken cancellationToken)
            {
                owner._fetches.Enqueue(settings);
                return owner.FetchItems(settings).ToAsyncEnumerable();
            }
        }

        private IEnumerable<SourceItem> FetchItems(OfferSourceSettings settings)
        {
            foreach (var item in read(settings))
            {
                yield return item;
            }
        }
    }

    /// <summary>A pipeline that records its calls and start/end events and, when <c>block</c> is true, waits inside each call.</summary>
    private sealed class BlockingPipeline(string name, ConcurrentQueue<string> events, bool block = true) : IDailyPipeline
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<DateTimeOffset> Calls { get; } = new();

        public ConcurrentQueue<PipelineRunOptions> Options { get; } = new();

        public Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken) =>
            RunAsync(deadline, PipelineRunOptions.Default, cancellationToken);

        public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, PipelineRunOptions options, CancellationToken cancellationToken)
        {
            Calls.Enqueue(deadline);
            Options.Enqueue(options);
            events.Enqueue($"{name}:start");
            if (block)
            {
                await _released.Task.WaitAsync(cancellationToken);
            }

            events.Enqueue($"{name}:end");
            return new PipelineRunSummary([], 0m, null, null, Delivered: false, OnTime: true, deadline);
        }
    }

    /// <summary>An extraction client whose calls wait until <see cref="Release"/>; <see cref="Entered"/> completes at the first call.</summary>
    private sealed class BlockingChatClient : IChatClient
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _released.TrySetResult();

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The blocking chat client does not stream.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A pipeline whose calls run <c>body</c> with their options; counts the calls that returned a summary.</summary>
    private sealed class DelegatePipelineWithOptions(Func<PipelineRunOptions, CancellationToken, Task> body) : IDailyPipeline
    {
        private int _finished;

        public int Finished => Volatile.Read(ref _finished);

        public Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken) =>
            RunAsync(deadline, PipelineRunOptions.Default, cancellationToken);

        public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, PipelineRunOptions options, CancellationToken cancellationToken)
        {
            await body(options, cancellationToken);
            Interlocked.Increment(ref _finished);
            return new PipelineRunSummary([], 0m, null, null, Delivered: false, OnTime: true, deadline);
        }
    }

    /// <summary>
    /// A pipeline whose numbered calls (from 1) run <c>body</c>; counts the calls that returned a summary, which carries
    /// <paramref name="extractionStop"/>.
    /// </summary>
    private sealed class DelegatePipeline(Func<int, CancellationToken, Task> body, ExtractionStop? extractionStop = null) : IDailyPipeline
    {
        private int _calls;
        private int _finished;

        public int Finished => Volatile.Read(ref _finished);

        public Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken) =>
            RunAsync(deadline, PipelineRunOptions.Default, cancellationToken);

        public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, PipelineRunOptions options, CancellationToken cancellationToken)
        {
            await body(Interlocked.Increment(ref _calls), cancellationToken);
            Interlocked.Increment(ref _finished);
            return new PipelineRunSummary([], 0m, null, null, Delivered: false, OnTime: true, deadline) { ExtractionStop = extractionStop };
        }
    }
}
