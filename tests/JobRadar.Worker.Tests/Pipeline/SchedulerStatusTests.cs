using JobRadar.Api.Tests.Support;
using JobRadar.Worker.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// The <c>scheduler status</c> command (#72, part of #101's worker evidence contracts) against a migrated Postgres
/// database: its stdout is the content-free key=value evidence the staging check reads. It writes to the process-wide
/// console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class SchedulerStatusTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task StatusOnAFreshDatabaseReportsRunningWithNoRunInProgressAndNoLastRun()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunStatusAsync(database);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(["scheduler=running", "run_in_progress=false", "last_scheduled_run_start=none"], run.Lines);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StatusAfterPauseReportsPausedAndAfterResumeReportsRunningAgain()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, await RunSchedulerAsync(["scheduler", "pause"], database));

        var paused = await RunStatusAsync(database);
        Assert.Equal(0, paused.ExitCode);
        Assert.Equal("scheduler=paused", paused.Lines[0]);

        Assert.Equal(0, await RunSchedulerAsync(["scheduler", "resume"], database));
        var running = await RunStatusAsync(database);
        Assert.Equal(0, running.ExitCode);
        Assert.Equal("scheduler=running", running.Lines[0]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StatusWhileAnotherSessionHoldsTheRunLockReportsARunInProgress()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var holder = await HoldLockAsync(database);
        try
        {
            var run = await RunStatusAsync(database);

            Assert.Equal(0, run.ExitCode);
            Assert.Equal("run_in_progress=true", run.Lines[1]);
        }
        finally
        {
            await holder.DisposeAsync();
        }

        var after = await RunStatusAsync(database);
        Assert.Equal("run_in_progress=false", after.Lines[1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StatusNamesTheLastScheduledRunStartOnceADueRunRecordedIt()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE pipeline_scheduler SET last_run_started_at = '2027-06-01T04:00:00Z' WHERE id = 1");
        }

        var run = await RunStatusAsync(database);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("last_scheduled_run_start=2027-06-01T04:00:00Z", run.Lines[2]);
    }

    private sealed record StatusRun(int ExitCode, IReadOnlyList<string> Lines);

    private static async Task<StatusRun> RunStatusAsync(string database)
    {
        int exitCode;
        using var console = new CapturedConsole();
        exitCode = await RunSchedulerAsync(["scheduler", "status"], database);
        return new StatusRun(exitCode, console.Lines.Where(l => l.Length > 0).ToList());
    }

    private static Task<int> RunSchedulerAsync(string[] args, string database) =>
        Task.Run(() => WorkerHost.RunAsync(args, builder =>
        {
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
            {
                ["ConnectionStrings:JobRadar"] = database,
            }));
            builder.Logging.ClearProviders();
        }));

    /// <summary>Takes the run lock on a session of its own, as a run in progress would; releasing unlocks it.</summary>
    private static async Task<IAsyncDisposable> HoldLockAsync(string database)
    {
        var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection))
        {
            command.Parameters.AddWithValue("key", PostgresPipelineRunGate.LockKey);
            await command.ExecuteNonQueryAsync();
        }

        return new Holder(connection);
    }

    /// <summary>A held run lock: disposing unlocks on the same session, then closes it, as a run's lease does.</summary>
    private sealed class Holder(NpgsqlConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection))
            {
                command.Parameters.AddWithValue("key", PostgresPipelineRunGate.LockKey);
                await command.ExecuteNonQueryAsync();
            }

            await connection.DisposeAsync();
        }
    }
}
