using System.Security.Cryptography;
using System.Threading.Channels;
using JobRadar.Api.Pages;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Caching.Memory;

namespace JobRadar.Api.Sources;

/// <summary>What happened to one address of a batch.</summary>
public enum BoardBatchStatus
{
    /// <summary>Not reached yet.</summary>
    Pending,

    /// <summary>Being set up right now.</summary>
    SettingUp,

    /// <summary>Set up and saved as its own Board source (<see cref="BoardBatchAddress.SourceId"/>).</summary>
    Added,

    /// <summary>A Board source with the same URL already exists; nothing was set up.</summary>
    Duplicate,

    /// <summary>Not an absolute http(s) address or too long (<see cref="BoardBatchAddress.Code"/>).</summary>
    Invalid,

    /// <summary>The setup refused or failed (<see cref="BoardBatchAddress.Code"/>); nothing was saved.</summary>
    SetupFailed,
}

/// <summary>One distinct address of a batch, in paste order, and its outcome so far.</summary>
public sealed record BoardBatchAddress(string Address, BoardBatchStatus Status, string? Code = null, long? SourceId = null)
{
    /// <summary>The pages a refused setup opened (<see cref="BoardSetupOutcome.PagesOpened"/>).</summary>
    public int PagesOpened { get; init; }

    /// <summary>The plans a refused setup tried (<see cref="BoardSetupOutcome.PlansTried"/>).</summary>
    public int PlansTried { get; init; }
}

/// <summary>A batch as it is now: every address's outcome in paste order, and whether the worker is done with it.</summary>
public sealed record BoardBatchSnapshot(IReadOnlyList<BoardBatchAddress> Addresses, bool Finished);

/// <summary>
/// The one filter every address of a batch is set up and saved with: an empty sentence means 'Bez filtra'.
/// <paramref name="Enabled"/> is whether the added rows are saved enabled.
/// </summary>
public sealed record BoardBatchFilter(string Sentence, SourceCriteria Criteria, long? FilterId, bool Enabled = true)
{
    /// <summary>No filter: empty sentence, empty criteria, no saved filter.</summary>
    public static BoardBatchFilter None { get; } = new(string.Empty, new SourceCriteria([]), null);
}

/// <summary>The result of <see cref="BoardBatches.Start"/>: a batch id, or a refusal code and no batch.</summary>
public sealed record BoardBatchStart(string? Id, string? RefusalCode);

/// <summary>Splits a pasted address list into distinct trimmed lines, each valid or invalid with a code.</summary>
public static class BoardBatchParser
{
    /// <summary>The most addresses one paste may hold (after blank lines and repeats are dropped).</summary>
    public const int MaxAddresses = 20;

    /// <summary>The paste holds no address.</summary>
    public const string NoAddresses = "no_addresses";

    /// <summary>The paste holds more than <see cref="MaxAddresses"/> addresses.</summary>
    public const string TooManyAddresses = "too_many_addresses";

    /// <summary>The address is longer than <see cref="SourcesModel.MaxSettingLength"/>.</summary>
    public const string AddressTooLong = "address_too_long";

    /// <summary>The address is not an absolute http or https URL.</summary>
    public const string AddressNotHttp = "address_not_http";

    /// <summary>The distinct addresses of <paramref name="pasted"/> in paste order, or a refusal code.</summary>
    public static (IReadOnlyList<BoardBatchAddress> Addresses, string? RefusalCode) Parse(string? pasted)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var addresses = new List<BoardBatchAddress>();
        foreach (var line in (pasted ?? string.Empty).Split('\n'))
        {
            var address = line.Trim();
            if (address.Length == 0 || !seen.Add(address))
            {
                continue;
            }

            addresses.Add(InvalidCode(address) is { } code
                ? new BoardBatchAddress(address, BoardBatchStatus.Invalid, code)
                : new BoardBatchAddress(address, BoardBatchStatus.Pending));
        }

        return addresses.Count switch
        {
            0 => ([], NoAddresses),
            > MaxAddresses => ([], TooManyAddresses),
            _ => (addresses, null),
        };
    }

    /// <summary>The rule of the single-board check: length first, then an absolute http(s) URI.</summary>
    private static string? InvalidCode(string address) =>
        address.Length > SourcesModel.MaxSettingLength ? AddressTooLong
        : !Uri.TryCreate(address, UriKind.Absolute, out var parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            ? AddressNotHttp : null;
}

/// <summary>
/// Board batches in this process's memory, under random ids, for <see cref="Lifetime"/>; <see cref="BoardBatchWorker"/>
/// works through them one at a time. A restart loses them.
/// </summary>
public sealed class BoardBatches(IMemoryCache cache)
{
    /// <summary>How long a batch is kept.</summary>
    public static readonly TimeSpan Lifetime = PendingBoardSetups.Lifetime;

    private const string Prefix = "board-batch:";

    private readonly Channel<Batch> _queue = Channel.CreateUnbounded<Batch>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Parses <paramref name="pasted"/> and queues the batch, or refuses it as a whole and creates none.</summary>
    public BoardBatchStart Start(string? pasted, BoardBatchFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var (addresses, refusal) = BoardBatchParser.Parse(pasted);
        if (refusal is not null)
        {
            return new BoardBatchStart(null, refusal);
        }

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var batch = new Batch(addresses, filter);
        cache.Set(Prefix + id, batch, Lifetime);
        if (!_queue.Writer.TryWrite(batch))
        {
            throw new InvalidOperationException("The board batch queue is closed.");
        }

        return new BoardBatchStart(id, null);
    }

    /// <summary>The batch with <paramref name="id"/> as it is now, or null when unknown or expired.</summary>
    public BoardBatchSnapshot? Find(string? id) =>
        !string.IsNullOrEmpty(id) && cache.TryGetValue(Prefix + id, out Batch? batch) && batch is not null ? batch.Snapshot() : null;

    /// <summary>The queued batches, for the worker.</summary>
    internal ChannelReader<Batch> Queue => _queue.Reader;

    /// <summary>One batch: its addresses (updated by the worker) and its filter.</summary>
    internal sealed class Batch(IReadOnlyList<BoardBatchAddress> addresses, BoardBatchFilter filter)
    {
        private readonly BoardBatchAddress[] _addresses = [.. addresses];
        private readonly Lock _lock = new();
        private bool _finished;

        public BoardBatchFilter Filter { get; } = filter;

        public int Count => _addresses.Length;

        public BoardBatchAddress this[int index]
        {
            get
            {
                lock (_lock)
                {
                    return _addresses[index];
                }
            }
        }

        public void Record(int index, BoardBatchAddress outcome)
        {
            lock (_lock)
            {
                _addresses[index] = outcome;
            }
        }

        public void Finish()
        {
            lock (_lock)
            {
                _finished = true;
            }
        }

        public BoardBatchSnapshot Snapshot()
        {
            lock (_lock)
            {
                return new BoardBatchSnapshot([.. _addresses], _finished);
            }
        }
    }
}

/// <summary>
/// Runs the queued batches one after another and each batch's addresses one at a time through
/// <see cref="IBoardSetupService"/>, saving each verified board straight away as its own enabled Board source. One
/// address's refusal or exception never stops the others; logs carry only counts, lengths and codes.
/// </summary>
public sealed partial class BoardBatchWorker(
    BoardBatches batches,
    IServiceScopeFactory scopes,
    ILogger<BoardBatchWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var batch in batches.Queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunAsync(batch, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown: pending batches are lost, like pending setups.
        }
    }

    private async Task RunAsync(BoardBatches.Batch batch, CancellationToken stoppingToken)
    {
        var filter = batch.Filter;
        var sentence = filter.Sentence.Length == 0 ? null : filter.Sentence;
        // The canonical form a source_filters row stores (no boardField key), so every row equals its filter's criteria as JSON.
        var criteria = sentence is null ? null : SourceFilter.CanonicalCriteria(filter.Criteria.ToJson());
        var setupCriteria = sentence is null ? new SourceCriteria([]) : filter.Criteria;
        LogBatchStarted(logger, batch.Count, filter.Sentence.Length, setupCriteria.Criteria.Count);
        for (var index = 0; index < batch.Count; index++)
        {
            var entry = batch[index];
            if (entry.Status != BoardBatchStatus.Pending)
            {
                continue;
            }

            batch.Record(index, entry with { Status = BoardBatchStatus.SettingUp });
            BoardBatchAddress outcome;
            try
            {
                outcome = await RunOneAsync(entry.Address, sentence, criteria, setupCriteria, filter, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogAddressFailed(logger, exception.GetType().Name, entry.Address.Length);
                outcome = entry with { Status = BoardBatchStatus.SetupFailed, Code = BoardSetupRefusals.SetupFailed };
            }

            batch.Record(index, outcome);
        }

        batch.Finish();
        var final = batch.Snapshot().Addresses;
        var added = final.Count(a => a.Status == BoardBatchStatus.Added);
        var duplicate = final.Count(a => a.Status == BoardBatchStatus.Duplicate);
        var invalid = final.Count(a => a.Status == BoardBatchStatus.Invalid);
        var failed = final.Count(a => a.Status == BoardBatchStatus.SetupFailed);
        LogBatchFinished(logger, added, duplicate, invalid, failed);
    }

    private async Task<BoardBatchAddress> RunOneAsync(
        string address, string? sentence, string? criteria, SourceCriteria setupCriteria, BoardBatchFilter filter, CancellationToken cancellationToken)
    {
        if (await IsSavedAsync(address, cancellationToken).ConfigureAwait(false))
        {
            return new BoardBatchAddress(address, BoardBatchStatus.Duplicate);
        }

        var uri = new Uri(address, UriKind.Absolute);
        BoardSetupOutcome outcome;
        await using (var setupScope = scopes.CreateAsyncScope())
        {
            var setup = setupScope.ServiceProvider.GetRequiredService<IBoardSetupService>();
            outcome = await setup.SetUpAsync(uri, setupCriteria, cancellationToken).ConfigureAwait(false);
        }

        if (outcome.TestRead is not { VerifiedPlan: { } plan })
        {
            var code = outcome.RefusalCode ?? BoardSetupRefusals.SetupFailed;
            LogAddressRefused(logger, code, address.Length);
            return new BoardBatchAddress(address, BoardBatchStatus.SetupFailed, code)
            {
                PagesOpened = outcome.PagesOpened,
                PlansTried = outcome.PlansTried,
            };
        }

        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<OfferSourceStore>();
        if (await IsSavedAsync(store, address, cancellationToken).ConfigureAwait(false))
        {
            // Saved by someone else while this address was being set up.
            return new BoardBatchAddress(address, BoardBatchStatus.Duplicate);
        }

        var host = uri.Host;
        var name = host.Length > OfferSource.MaxDisplayNameLength ? host[..OfferSource.MaxDisplayNameLength] : host;
        var saved = await store.AddAsync(name, OfferSource.BoardKind, address, sentence, criteria, plan.ToJson(), filter.FilterId, filter.Enabled, cancellationToken)
            .ConfigureAwait(false);
        LogAddressAdded(logger, saved.Id, address.Length);
        return new BoardBatchAddress(address, BoardBatchStatus.Added, SourceId: saved.Id);
    }

    private async Task<bool> IsSavedAsync(string address, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await IsSavedAsync(scope.ServiceProvider.GetRequiredService<OfferSourceStore>(), address, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsSavedAsync(OfferSourceStore store, string address, CancellationToken cancellationToken) =>
        (await store.ListAsync(cancellationToken).ConfigureAwait(false))
            .Any(s => s.Kind == OfferSource.BoardKind && string.Equals(s.Url, address, StringComparison.Ordinal));

    [LoggerMessage(Level = LogLevel.Information, Message = "board batch started: addresses {AddressCount}, filter length {FilterLength}, criteria {CriteriaCount}")]
    private static partial void LogBatchStarted(ILogger logger, int addressCount, int filterLength, int criteriaCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "board batch finished: added {Added}, duplicate {Duplicate}, invalid {Invalid}, setup failed {SetupFailed}")]
    private static partial void LogBatchFinished(ILogger logger, int added, int duplicate, int invalid, int setupFailed);

    [LoggerMessage(Level = LogLevel.Information, Message = "board batch address added: source {SourceId}, address length {AddressLength}")]
    private static partial void LogAddressAdded(ILogger logger, long sourceId, int addressLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "board batch address refused: {Reason}, address length {AddressLength}")]
    private static partial void LogAddressRefused(ILogger logger, string reason, int addressLength);

    [LoggerMessage(Level = LogLevel.Warning, Message = "board batch address failed: {ExceptionType}, address length {AddressLength}")]
    private static partial void LogAddressFailed(ILogger logger, string exceptionType, int addressLength);
}
