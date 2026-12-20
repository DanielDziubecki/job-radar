using System.Collections.Concurrent;
using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Pipeline;
using JobRadar.Worker.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// The run lock and the paused flag shared by the scheduler and the <c>run-pipeline</c> / <c>scheduler</c> commands, on
/// one migrated Postgres database, with a fake clock and blocking fake pipelines. Connections carry a short
/// CommandTimeout, so a lock wait that honoured it would fail inside the test.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class SchedulerGateTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    /// <summary>Longer than the connections' one-second CommandTimeout.</summary>
    private static readonly TimeSpan LongerThanCommandTimeout = TimeSpan.FromSeconds(2.5);

    private static readonly DateTimeOffset Start = new(2027, 6, 1, 3, 0, 0, TimeSpan.Zero);

    /// <summary>06:00 Warsaw on 2027-06-01 and 2027-06-02.</summary>
    private static readonly DateTimeOffset FirstRunAt = new(2027, 6, 1, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SecondRunAt = new(2027, 6, 2, 4, 0, 0, TimeSpan.Zero);

    // ---- AC9: a manual run and a due scheduled run never overlap -------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADueScheduledRunWaitsPastTheCommandTimeoutForARunPipelineThatHoldsTheLockAndStartsOnlyAfterItEnds()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var events = new ConcurrentQueue<string>();
        var manual = new BlockingPipeline("manual", events);
        var scheduled = new BlockingPipeline("scheduled", events, block: false);
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        using var host = BuildScheduledHost(database, time, scheduled, logs);
        await host.StartAsync();
        await Task.Delay(Settle);

        var command = RunCommandAsync(["run-pipeline"], database, manual);
        await manual.Entered.WaitAsync(WaitLimit);
        await AdvanceTo(time, FirstRunAt);
        await Task.Delay(LongerThanCommandTimeout);

        Assert.Empty(scheduled.Calls);
        manual.Release();
        Assert.Equal(0, await command.WaitAsync(WaitLimit));
        await WaitFor(() => !scheduled.Calls.IsEmpty, "the scheduled run never started after the lock was released");
        await host.StopAsync();

        Assert.Equal(["manual:start", "manual:end", "scheduled:start", "scheduled:end"], events);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StoppingTheHostEndsAScheduledRunsWaitForTheLockWithoutCallingThePipeline()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var scheduled = new BlockingPipeline("scheduled", new ConcurrentQueue<string>(), block: false);
        var time = new FakeTimeProvider(Start);
        var holder = await HoldLockAsync(database);
        try
        {
            using var host = BuildScheduledHost(database, time, scheduled, new CollectingLoggerProvider());
            await host.StartAsync();
            await Task.Delay(Settle);
            await AdvanceTo(time, FirstRunAt);
            await Task.Delay(LongerThanCommandTimeout);

            var stopwatch = Stopwatch.StartNew();
            await host.StopAsync().WaitAsync(WaitLimit);

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), "the lock wait did not end with the host");
            Assert.Empty(scheduled.Calls);
        }
        finally
        {
            await holder.DisposeAsync();
        }
    }

    // ---- AC10: while paused a due run is skipped; run-pipeline still runs; resume restores the next RunAt ----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhilePausedADueRunIsSkippedAndLoggedARunPipelineStillRunsAndAfterResumeTheNextDueRunCallsThePipeline()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var events = new ConcurrentQueue<string>();
        var scheduled = new BlockingPipeline("scheduled", events, block: false);
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        Assert.Equal(0, await RunCommandAsync(["scheduler", "pause"], database));
        Assert.True(await PausedAsync(database));
        using var host = BuildScheduledHost(database, time, scheduled, logs);
        await host.StartAsync();
        await Task.Delay(Settle);

        await AdvanceTo(time, FirstRunAt);
        await WaitFor(() => logs.Entries.Any(IsPausedSkip), "the paused skip was never logged");
        Assert.Empty(scheduled.Calls);
        var skip = Assert.Single(logs.Entries, IsPausedSkip);
        Assert.Equal(LogLevel.Information, skip.Level);

        var manual = new BlockingPipeline("manual", events, block: false);
        Assert.Equal(0, await RunCommandAsync(["run-pipeline"], database, manual));
        Assert.Single(manual.Calls);

        Assert.Equal(0, await RunCommandAsync(["scheduler", "resume"], database));
        Assert.False(await PausedAsync(database));
        await AdvanceTo(time, SecondRunAt);
        await WaitFor(() => !scheduled.Calls.IsEmpty, "the run after resume never called the pipeline");
        await host.StopAsync();

        Assert.Equal(SecondRunAt, Assert.Single(scheduled.Calls));
        Assert.Single(logs.Entries, IsPausedSkip);
    }

    // ---- AC11: pause returns only after a scheduled run in progress ends ----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SchedulerPauseDuringAScheduledRunWaitsPastTheCommandTimeoutUntilTheRunEndsAndTheNextDueRunIsSkipped()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var events = new ConcurrentQueue<string>();
        var scheduled = new BlockingPipeline("scheduled", events);
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        using var host = BuildScheduledHost(database, time, scheduled, logs);
        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, FirstRunAt);
        await scheduled.Entered.WaitAsync(WaitLimit);

        var pause = RunCommandAsync(["scheduler", "pause"], database);
        await Task.Delay(LongerThanCommandTimeout);

        Assert.False(pause.IsCompleted, "pause returned while the scheduled run was still in progress");
        Assert.True(await PausedAsync(database));
        scheduled.Release();
        Assert.Equal(0, await pause.WaitAsync(WaitLimit));
        Assert.Equal(["scheduled:start", "scheduled:end"], events);

        await AdvanceTo(time, SecondRunAt);
        await WaitFor(() => logs.Entries.Any(IsPausedSkip), "the next due run was not skipped");
        await host.StopAsync();

        Assert.Equal(FirstRunAt, Assert.Single(scheduled.Calls));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASchedulerCommandWithAnExtraArgumentExitsTwoAndLeavesThePausedFlagUnchanged()
    {
        var database = await ShortTimeoutDatabaseAsync();
        Assert.Equal(0, await RunCommandAsync(["scheduler", "pause"], database));

        var exitCode = await RunCommandAsync(["scheduler", "resume", "--preview"], database);

        Assert.Equal(2, exitCode);
        Assert.True(await PausedAsync(database));
    }

    // ---- #72: the last scheduled run start is the staging check's evidence ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADueScheduledRunRecordsItsStartEvenWhenThePausedSchedulerSkipsIt()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var scheduled = new BlockingPipeline("scheduled", new ConcurrentQueue<string>(), block: false);
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        Assert.Equal(0, await RunCommandAsync(["scheduler", "pause"], database));
        using var host = BuildScheduledHost(database, time, scheduled, logs);
        await host.StartAsync();
        await Task.Delay(Settle);
        Assert.Null(await LastRunStartedAsync(database));

        await AdvanceTo(time, FirstRunAt);
        await WaitFor(() => logs.Entries.Any(IsPausedSkip), "the paused skip was never logged");

        // Even a skipped due run is scheduled activity: the staging check must not span RunAt.
        Assert.Equal(FirstRunAt, await LastRunStartedAsync(database));
        Assert.Empty(scheduled.Calls);
        await host.StopAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADueScheduledRunThatRunsRecordsItsStartAndAManualRunPipelineLeavesItUnchanged()
    {
        var database = await ShortTimeoutDatabaseAsync();
        var scheduled = new BlockingPipeline("scheduled", new ConcurrentQueue<string>(), block: false);
        var time = new FakeTimeProvider(Start);
        using var host = BuildScheduledHost(database, time, scheduled, new CollectingLoggerProvider());
        await host.StartAsync();
        await Task.Delay(Settle);

        await AdvanceTo(time, FirstRunAt);
        await WaitFor(() => !scheduled.Calls.IsEmpty, "the scheduled run never started");
        Assert.Equal(FirstRunAt, await LastRunStartedAsync(database));

        // The staging check's preview and publication are manual runs: they must not move the scheduled-run evidence.
        var manual = new BlockingPipeline("manual", new ConcurrentQueue<string>(), block: false);
        Assert.Equal(0, await RunCommandAsync(["run-pipeline"], database, manual));
        Assert.Single(manual.Calls);
        Assert.Equal(FirstRunAt, await LastRunStartedAsync(database));
        await host.StopAsync();
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static bool IsPausedSkip(CapturedLogEntry entry) =>
        entry.Category == typeof(PipelineHostedService).FullName
        && entry.Message.Contains("skipped: the scheduler is paused", StringComparison.Ordinal);

    /// <summary>A migrated database whose connection string sets a one-second CommandTimeout.</summary>
    private async Task<string> ShortTimeoutDatabaseAsync()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        return new NpgsqlConnectionStringBuilder(database) { CommandTimeout = 1 }.ConnectionString;
    }

    private static async Task<bool> PausedAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.PipelineSchedulers.Where(s => s.Id == 1).Select(s => s.Paused).SingleAsync();
    }

    private static async Task<DateTimeOffset?> LastRunStartedAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.PipelineSchedulers.Where(s => s.Id == 1).Select(s => s.LastRunStartedAt).SingleAsync();
    }

    /// <summary>Takes the run lock on a session of its own, as another run would.</summary>
    private static async Task<IAsyncDisposable> HoldLockAsync(string database)
    {
        var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection))
        {
            command.Parameters.AddWithValue("key", PostgresPipelineRunGate.LockKey);
            await command.ExecuteNonQueryAsync();
        }

        return connection;
    }

    /// <summary>The real worker host (scheduler included) on <paramref name="database"/>, with a fake clock and pipeline.</summary>
    private static IHost BuildScheduledHost(string database, TimeProvider time, IDailyPipeline pipeline, CollectingLoggerProvider logs)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            ["Pipeline:RunAt"] = "06:00:00",
            ["Pipeline:TimeZone"] = "Europe/Warsaw",
        }));
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(pipeline);
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        return builder.Build();
    }

    /// <summary>Runs a one-shot worker command on <paramref name="database"/>, with <paramref name="pipeline"/> as the pipeline.</summary>
    private static Task<int> RunCommandAsync(string[] args, string database, IDailyPipeline? pipeline = null) =>
        Task.Run(() => WorkerHost.RunAsync(args, builder =>
        {
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
            {
                ["ConnectionStrings:JobRadar"] = database,
            }));
            if (pipeline is not null)
            {
                builder.Services.AddSingleton(pipeline);
            }

            builder.Logging.ClearProviders();
        }));

    /// <summary>Advances the fake clock in steps of at most an hour, letting the scheduler react after each.</summary>
    private static async Task AdvanceTo(FakeTimeProvider time, DateTimeOffset target)
    {
        while (time.GetUtcNow() < target)
        {
            var step = target - time.GetUtcNow();
            time.Advance(step > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : step);
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        await Task.Delay(Settle);
    }

    private static async Task WaitFor(Func<bool> condition, string message)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < WaitLimit, message);
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    /// <summary>
    /// A pipeline that records its calls (by deadline) and start/end events and, when <c>block</c> is true, waits inside
    /// each call until <see cref="Release"/>.
    /// </summary>
    private sealed class BlockingPipeline(string name, ConcurrentQueue<string> events, bool block = true) : IDailyPipeline
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<DateTimeOffset> Calls { get; } = new();

        public Task Entered => _entered.Task;

        public void Release() => _released.TrySetResult();

        public Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken) =>
            RunAsync(deadline, PipelineRunOptions.Default, cancellationToken);

        public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, PipelineRunOptions options, CancellationToken cancellationToken)
        {
            Calls.Enqueue(deadline.AddHours(-1));
            events.Enqueue($"{name}:start");
            _entered.TrySetResult();
            if (block)
            {
                await _released.Task.WaitAsync(cancellationToken);
            }

            events.Enqueue($"{name}:end");
            return new PipelineRunSummary([], 0m, null, null, Delivered: false, OnTime: true, deadline);
        }
    }
}
