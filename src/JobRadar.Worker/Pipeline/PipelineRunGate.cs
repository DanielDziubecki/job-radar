using System.Data.Common;
using JobRadar.Core.Database;

namespace JobRadar.Worker.Pipeline;

/// <summary>
/// What keeps daily pipeline runs apart: one lock shared by every run against the database (the scheduler's and
/// <c>run-pipeline</c>'s), and the scheduler's paused flag (<c>pipeline_scheduler</c>).
/// </summary>
public interface IPipelineRunGate
{
    /// <summary>
    /// Waits, with no time limit, until this caller holds the run lock; disposing the result releases it. Only
    /// <paramref name="cancellationToken"/> (e.g. host shutdown) ends the wait.
    /// </summary>
    Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken);

    /// <summary>True when the scheduler is paused; a missing row means not paused.</summary>
    Task<bool> IsPausedAsync(CancellationToken cancellationToken);

    /// <summary>Sets the scheduler's paused flag.</summary>
    Task SetPausedAsync(bool paused, CancellationToken cancellationToken);

    /// <summary>
    /// Records when a due scheduled run started processing, before the paused flag is read: even a run then skipped
    /// while paused is scheduled activity, and the staging check (#72) must not span <c>Pipeline:RunAt</c>. Manual
    /// <c>run-pipeline</c> runs never call this.
    /// </summary>
    Task RecordScheduledRunStartAsync(DateTimeOffset startedAt, CancellationToken cancellationToken);

    /// <summary>
    /// The scheduler's state for <c>scheduler status</c>: the paused flag, whether a run holds the lock right now
    /// (probed without waiting), and the last recorded scheduled run start.
    /// </summary>
    Task<SchedulerStatus> GetStatusAsync(CancellationToken cancellationToken);
}

/// <summary>The scheduler's state as <c>scheduler status</c> reports it; a null last start means no due run yet.</summary>
public sealed record SchedulerStatus(bool Paused, bool RunInProgress, DateTimeOffset? LastScheduledRunStart);

/// <summary>
/// The Postgres gate: a session-level <c>pg_advisory_lock</c> on <see cref="LockKey"/>, held on a connection of its own
/// for the whole run. Acquiring it runs with <c>CommandTimeout = 0</c> (no limit, whatever the connection string
/// says) and is cancelled through the token. The paused flag is the one <c>pipeline_scheduler</c> row.
/// </summary>
public sealed class PostgresPipelineRunGate(IDbConnectionFactory connections) : IPipelineRunGate
{
    /// <summary>The advisory lock key every daily pipeline run takes.</summary>
    public const long LockKey = 5363613787182358898; // 0x4A6F625261646172, "JobRadar" in ASCII

    private const string LockSql = "SELECT pg_advisory_lock(5363613787182358898)";
    private const string UnlockSql = "SELECT pg_advisory_unlock(5363613787182358898)";
    private const string SetPausedSql = "INSERT INTO pipeline_scheduler (id, paused, updated_at) VALUES (1, @paused, now()) ON CONFLICT (id) DO UPDATE SET paused = EXCLUDED.paused, updated_at = EXCLUDED.updated_at";
    private const string RecordStartSql = "UPDATE pipeline_scheduler SET last_run_started_at = @startedAt WHERE id = 1";
    private const string StatusSql = "SELECT paused, last_run_started_at FROM pipeline_scheduler WHERE id = 1";
    private const string TryLockSql = "SELECT pg_try_advisory_lock(5363613787182358898)";

    /// <inheritdoc />
    public async Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = LockSql;
            // No limit: a run may take as long as it takes, and the wait only ends with the lock or the token.
            command.CommandTimeout = 0;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(connection);
        }
        catch
        {
            // Closing the session drops anything it held.
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsPausedAsync(CancellationToken cancellationToken)
    {
        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT paused FROM pipeline_scheduler WHERE id = 1";
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
    }

    /// <inheritdoc />
    public async Task SetPausedAsync(bool paused, CancellationToken cancellationToken)
    {
        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = SetPausedSql;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "paused";
            parameter.Value = paused;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task RecordScheduledRunStartAsync(DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = RecordStartSql;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "startedAt";
            parameter.Value = startedAt.ToUniversalTime();
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<SchedulerStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var paused = false;
        DateTimeOffset? lastStart = null;
        var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = StatusSql;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                paused = reader.GetBoolean(0);
                lastStart = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetFieldValue<DateTimeOffset>(1);
            }
        }

        // A run in progress holds the lock on its own session: try it without waiting, and give it straight back.
        var probe = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (probe.ConfigureAwait(false))
        {
            await using var command = probe.CreateCommand();
            command.CommandText = TryLockSql;
            var acquired = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
            if (acquired)
            {
                command.CommandText = UnlockSql;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return new SchedulerStatus(paused, !acquired, lastStart);
        }
    }

    private sealed class Lease(DbConnection connection) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = UnlockSql;
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                // Closing the session releases the lock even when the unlock above failed.
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
