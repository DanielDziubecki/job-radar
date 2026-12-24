using System.Runtime.CompilerServices;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Counts the pages a managed source's fetcher returns during its run (#369): <see cref="IngestionJob"/> opens a count
/// around one source's fetch, and every <see cref="IPublicSourceFetcher"/> bumps it once per fetched page (listing,
/// API, feed or offer page). The count flows with the async call chain, so no adapter changes and a fetch outside an
/// ingestion run (board setup, test read) counts nothing.
/// </summary>
internal static class FetchedPages
{
    private static readonly AsyncLocal<StrongBox<int>?> Counter = new();

    /// <summary>Starts a new count for the current async flow (and the calls it makes) and returns it; it ends when the calling async method returns.</summary>
    public static StrongBox<int> Begin()
    {
        var counter = new StrongBox<int>();
        Counter.Value = counter;
        return counter;
    }

    /// <summary>One page was fetched; a no-op outside a count.</summary>
    public static void Fetched()
    {
        if (Counter.Value is { } counter)
        {
            Interlocked.Increment(ref counter.Value);
        }
    }
}
