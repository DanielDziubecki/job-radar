using System.Data.Common;
using JobRadar.Core.Profile;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace JobRadar.Api.Tests.Support;

/// <summary>Counts every database command an <c>OfferDbContext</c> is about to execute (reader, non-query and scalar).</summary>
public sealed class CountingCommandInterceptor : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }
}

/// <summary>An <see cref="IProfileProvider"/> that counts its calls and passes them to <paramref name="inner"/>.</summary>
public sealed class CountingProfileProvider(IProfileProvider inner) : IProfileProvider
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Profile GetProfile()
    {
        Interlocked.Increment(ref _calls);
        return inner.GetProfile();
    }
}

/// <summary>Counts every connection an <c>OfferDbContext</c> is about to open, by the host it targets.</summary>
public sealed class CountingConnectionInterceptor : DbConnectionInterceptor
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _hosts = new();

    public int OpeningsTo(string host) => _hosts.Count(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase));

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        _hosts.Enqueue(connection.DataSource);
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        _hosts.Enqueue(connection.DataSource);
        return ValueTask.FromResult(result);
    }
}
