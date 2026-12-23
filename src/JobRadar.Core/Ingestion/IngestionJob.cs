using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>One ingestion run over every enabled source.</summary>
public interface IIngestionJob
{
    /// <summary>Pulls from every enabled source and stores its raw offers; returns one summary per source.</summary>
    Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken);

    /// <summary>Optionally includes managed sources for the scheduled worker.</summary>
    Task<IngestionRunSummary> RunAsync(bool includeManagedSources, CancellationToken cancellationToken) => RunAsync(cancellationToken);

    /// <summary>
    /// A run-now: reads only the enabled managed source stored under <paramref name="archiveKey"/> (no configured source)
    /// and records its fetch result as a scheduled run does. A key no enabled source has any more reads nothing.
    /// </summary>
    Task<IngestionRunSummary> RunManagedSourceAsync(string archiveKey, CancellationToken cancellationToken) => RunAsync(cancellationToken);
}

/// <summary>
/// The outcome of one run: one entry per enabled source, and <see cref="Fixture"/>, the content-free outcome of the
/// Fixture sources: <see cref="FixtureOff"/> when none is enabled, a skip reason
/// (<see cref="FixtureOfferSource.GuardClosedReason"/>, <see cref="FixtureOfferSource.FolderMissingReason"/>) when the
/// first enabled one was skipped, otherwise <see cref="FixtureIngested"/>.
/// </summary>
public sealed record IngestionRunSummary(IReadOnlyList<SourceRunSummary> Sources)
{
    /// <summary>No Fixture source is enabled.</summary>
    public const string FixtureOff = "off";

    /// <summary>A Fixture source was read.</summary>
    public const string FixtureIngested = "ingested";

    /// <summary>The Fixture outcome of the run.</summary>
    public string Fixture { get; init; } = FixtureOff;
}

/// <summary>
/// The outcome for one source. <see cref="Source"/> is the configured name or a content-free alias for a managed source.
/// <see cref="SourceFailed"/> is true when the source threw; the counts then
/// hold what was processed before it did (all zero when it threw before yielding anything). <see cref="SkipReason"/>
/// is the reason code of a source that read nothing on purpose (all counts zero; not a failure), else null.
/// <see cref="FailureReason"/> is <see cref="OfferSource.BoardUnreadableReason"/> for a managed Board source that can't be
/// read: recorded as failed, but not a <see cref="SourceFailed"/> that stops the run (#267); for a failed managed
/// non-Board source it is the fetcher's reason code (<see cref="SourceFetchFailedException.Reason"/>) or
/// <c>source_failed</c>; else null.
/// </summary>
public sealed record SourceRunSummary(string Source, int New, int Updated, int Unchanged, int Failed, bool SourceFailed, string? SkipReason = null, string? FailureReason = null);

/// <summary>
/// Pulls every enabled source from the <see cref="OfferSourceRegistry"/> and saves each offer through the
/// <see cref="IRawOfferStore"/>, resolved in a new DI scope per source: new offers are inserted, offers with a new
/// content hash are updated and the rest are left unchanged. A source that throws is logged and marked failed;
/// the others still run. A managed Board source that throws, yields only unparsable entries, or yields nothing although
/// offers were archived under its key before is <see cref="OfferSource.BoardUnreadableReason"/> instead. Only scheduled runs and run-now runs read or record results in the managed source store.
/// For a source whose plan has a detail part (<see cref="IOfferPageSource"/>, #271), a fully read known offer is left
/// unchanged; a new or not-fully-read offer is stored with its listing payload and marked, judged on that payload with
/// <see cref="ICriteriaJudge"/> (unless a check for that hash exists), and, unless dropped and while the run's
/// <see cref="OfferPagesOptions.MaxPerRun"/> lasts, its page is read and the row upgraded in place. A page that can't
/// be read leaves the offer marked for the next run; it never fails the source.
/// </summary>
public sealed partial class IngestionJob(
    OfferSourceRegistry registry,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<IngestionJob> logger,
    IOptions<IngestionOptions> options) : IIngestionJob
{
    private const string ManagedFailureReason = "source_failed";

    /// <inheritdoc />
    public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken) => RunAsync(false, cancellationToken);

    /// <inheritdoc />
    public async Task<IngestionRunSummary> RunAsync(bool includeManagedSources, CancellationToken cancellationToken)
    {
        var managed = includeManagedSources ? await ManagedSourcesAsync(cancellationToken).ConfigureAwait(false) : [];
        return await RunSourcesAsync(registry.GetEnabledSources(), managed, nextStage: null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IngestionRunSummary> RunManagedSourceAsync(string archiveKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        // The same snapshot as a scheduled run, so the source keeps the managed-N alias it has there.
        var managed = (await ManagedSourcesAsync(cancellationToken).ConfigureAwait(false))
            .Where(s => string.Equals(s.Name, archiveKey, StringComparison.Ordinal))
            .ToList();
        // The run-now goes on to extraction and ranking: the row stays active as 'processing' until RunNowService ends it.
        return await RunSourcesAsync([], managed, OfferSource.RunStageProcessing, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ConfiguredSource>> ManagedSourcesAsync(CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using var lifetime = scope.ConfigureAwait(false);
        return await registry.GetEnabledManagedSourcesAsync(scope.ServiceProvider.GetRequiredService<OfferSourceStore>(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IngestionRunSummary> RunSourcesAsync(
        IReadOnlyList<ConfiguredSource> configured, IReadOnlyList<ConfiguredSource> managed, string? nextStage, CancellationToken cancellationToken)
    {
        var summaries = new List<SourceRunSummary>();
        string? fixture = null;
        var budget = new PageBudget(options.Value.OfferPages.MaxPerRun);
        foreach (var source in configured)
        {
            var summary = await RunSourceAsync(source, budget, progress: null, cancellationToken).ConfigureAwait(false);
            summaries.Add(summary);
            if (fixture is null && string.Equals(source.Settings?.Kind, FixtureOfferSource.KindName, StringComparison.OrdinalIgnoreCase))
            {
                fixture = summary.SkipReason ?? IngestionRunSummary.FixtureIngested;
            }
        }

        foreach (var source in managed)
        {
            var progress = new SourceProgress(scopes, timeProvider, logger, source.Name, source.ManagedLogName!);
            SourceRunSummary summary;
            try
            {
                await progress.StartAsync(cancellationToken).ConfigureAwait(false);
                summary = await RunSourceAsync(source, budget, progress, cancellationToken).ConfigureAwait(false);
                await progress.WriteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown or a run-now timeout: the row must not stay active; the counts written so far stay.
                await progress.EndAsync().ConfigureAwait(false);
                throw;
            }

            var completed = timeProvider.GetUtcNow().ToUniversalTime();
            var reason = summary.FailureReason ?? (summary.SourceFailed ? ManagedFailureReason : null);
            var result = new OfferSourceFetchResult(completed,
                reason is null ? OfferSourceFetchStatus.Succeeded : OfferSourceFetchStatus.Failed,
                summary.New + summary.Updated + summary.Unchanged,
                reason)
            {
                OffersSaved = summary.New + summary.Updated,
            };
            var scope = scopes.CreateAsyncScope();
            await using var lifetime = scope.ConfigureAwait(false);
            await scope.ServiceProvider.GetRequiredService<OfferSourceStore>()
                .RecordFetchResultAsync(source.Name, result, nextStage, cancellationToken).ConfigureAwait(false);
            summaries.Add(summary);
        }

        return new IngestionRunSummary(summaries) { Fixture = fixture ?? IngestionRunSummary.FixtureOff };
    }

    private async Task<SourceRunSummary> RunSourceAsync(ConfiguredSource configured, PageBudget budget, SourceProgress? progress, CancellationToken cancellationToken)
    {
        var managed = configured.ManagedLogName is not null;
        var board = managed && string.Equals(configured.Kind, OfferSource.BoardKind, StringComparison.Ordinal);
        var name = configured.ManagedLogName ?? configured.Name;
        int inserted = 0, updated = 0, unchanged = 0, failed = 0, ordinal = 0;
        var started = timeProvider.GetTimestamp();
        LogSourceStarted(logger, name);
        progress?.CountPages();
        try
        {
            // Created inside the failure boundary: a source that can't be built fails alone.
            var source = configured.Create();
            using var sourceLifetime = source as IDisposable;
            var pages = source is IOfferPageSource { HasDetailPart: true } detail ? detail : null;
            if (source.SkipReason() is { } skipReason)
            {
                var reason = managed ? "source_skipped" : skipReason;
                LogSourceSkipped(logger, name, reason);
                return new SourceRunSummary(name, 0, 0, 0, 0, SourceFailed: false, reason);
            }

            var scope = scopes.CreateAsyncScope();
            await using var scopeLifetime = scope.ConfigureAwait(false);
            var store = scope.ServiceProvider.GetRequiredService<IRawOfferStore>();
            await foreach (var item in source.FetchAsync(cancellationToken).ConfigureAwait(false))
            {
                ordinal++;
                if (progress is not null)
                {
                    progress.OffersScanned = ordinal;
                    await progress.WriteIfDueAsync(cancellationToken).ConfigureAwait(false);
                }

                if (item.Offer is not { } offer)
                {
                    failed++;
                    if (managed)
                    {
                        LogManagedEntrySkipped(logger, name, ordinal, "parse_failed");
                    }
                    else
                    {
                        LogEntrySkipped(logger, name, item.FailedEntry ?? string.Empty, item.FailureReason ?? string.Empty);
                    }

                    continue;
                }

                var raw = new RawOffer(configured.Name, offer.ExternalId, timeProvider.GetUtcNow().ToUniversalTime(), offer.Payload, ContentHash(offer.Payload));
                var saved = pages is null
                    ? await store.SaveAsync(raw, cancellationToken).ConfigureAwait(false)
                    : await SaveWithPageAsync(scope.ServiceProvider, store, pages, source.Settings.Criteria, raw, offer, budget, name, ordinal, progress, cancellationToken).ConfigureAwait(false);
                switch (saved)
                {
                    case RawOfferSaveResult.Inserted:
                        inserted++;
                        break;
                    case RawOfferSaveResult.Updated:
                        updated++;
                        break;
                    default:
                        unchanged++;
                        break;
                }
            }

            var parsed = ordinal - failed;
            LogEntriesRead(logger, name, ordinal, parsed);

            // A board that read offers before and now matches nothing, or whose every entry failed, changed its layout.
            if (board && inserted + updated + unchanged == 0
                && (ordinal > 0 || await scope.ServiceProvider.GetRequiredService<OfferSourceStore>()
                    .HasArchivedOffersAsync(configured.Name, cancellationToken).ConfigureAwait(false)))
            {
                return BoardUnreadable(name, 0, 0, 0, failed, started);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (board)
            {
                return BoardUnreadable(name, inserted, updated, unchanged, failed, started);
            }

            string? managedReason = null;
            if (managed)
            {
                // The fetcher's fixed reason code (timeout, response_too_large, ...) tells the owner why; anything else stays generic.
                managedReason = exception is SourceFetchFailedException fetchFailure ? fetchFailure.Reason : ManagedFailureReason;
                LogManagedSourceFailed(logger, name, managedReason);
            }
            else
            {
                LogSourceFailed(logger, name, exception.GetType().Name);
            }

            var partial = new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: true, FailureReason: managedReason);
            var partialMs = Elapsed(started);
            LogSourceSaved(logger, name, partial.New, partial.Updated, partial.Unchanged, partial.Failed, partialMs);
            return partial;
        }

        var durationMs = Elapsed(started);
        LogSourceSaved(logger, name, inserted, updated, unchanged, failed, durationMs);
        return new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: false);
    }

    /// <summary>
    /// Stores one offer of a detail-plan source (#271): fully read known offers are left as they are; the rest are
    /// stored marked with the listing payload, pre-judged, and upgraded with the page's content when it is read.
    /// </summary>
    private async Task<RawOfferSaveResult> SaveWithPageAsync(
        IServiceProvider provider, IRawOfferStore store, IOfferPageSource pages, string? criteriaJson, RawOffer raw, SourceOffer offer,
        PageBudget budget, string name, int ordinal, SourceProgress? progress, CancellationToken cancellationToken)
    {
        var stored = await store.FindAsync(raw.Source, raw.ExternalId, cancellationToken).ConfigureAwait(false);
        if (stored is { NotFullyRead: false })
        {
            return RawOfferSaveResult.Unchanged;
        }

        raw.NotFullyReadSince = raw.FetchedAt;
        var saved = await store.SaveListingAsync(raw, cancellationToken).ConfigureAwait(false);
        if (await IsDroppedOnListingAsync(provider, store, criteriaJson, raw, cancellationToken).ConfigureAwait(false))
        {
            // Dropped on the listing: never opened, and judged once only (ExtractionJob reuses the check for this hash).
            await store.ClearMarkerAsync(raw.Id, cancellationToken).ConfigureAwait(false);
            return saved;
        }

        if (!budget.TryTake())
        {
            LogOfferPageNotRead(logger, name, ordinal, PageCapReason);
            return saved;
        }

        OfferPageResult page;
        try
        {
            if (progress is not null)
            {
                await progress.ChangeStageAsync(OfferSource.RunStageOfferPages, cancellationToken).ConfigureAwait(false);
            }

            page = await pages.ReadPageAsync(offer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            page = OfferPageResult.Failed(BoardOfferPageReader.FetchFailedReason);
        }

        if (progress is not null)
        {
            await progress.ChangeStageAsync(OfferSource.RunStageListing, cancellationToken).ConfigureAwait(false);
        }

        if (!page.Succeeded || FullPayload(raw.Payload, page.Content!) is not { } full)
        {
            LogOfferPageNotRead(logger, name, ordinal, page.Reason ?? BoardOfferPageReader.NotFoundOnPageReason);
            return saved;
        }

        await store.UpgradeAsync(raw.Id, full, ContentHash(full), raw.FetchedAt, cancellationToken).ConfigureAwait(false);
        return stored is null ? RawOfferSaveResult.Inserted : RawOfferSaveResult.Updated;
    }

    /// <summary>
    /// Whether the listing payload clearly fails the source's criteria: <see cref="CriteriaDropRule.IsDrop"/> on the
    /// judge's verdicts, saved as the offer's check for this hash. A check already stored for the hash is reused; no
    /// non-salary criterion, no judge or a failed call keeps the offer.
    /// </summary>
    private async Task<bool> IsDroppedOnListingAsync(IServiceProvider provider, IRawOfferStore store, string? criteriaJson, RawOffer raw, CancellationToken cancellationToken)
    {
        if (criteriaJson is null)
        {
            return false;
        }

        SourceCriteria criteria;
        try
        {
            criteria = SourceCriteria.FromJson(criteriaJson);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!criteria.Criteria.Any(c => c.Kind != SourceCriterionKind.SalaryFloor))
        {
            return false;
        }

        if (await store.FindCheckAsync(raw.Id, raw.ContentHash, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing == CriteriaCheckOutcome.Dropped;
        }

        if (provider.GetService<ICriteriaJudge>() is not { } judge)
        {
            return false;
        }

        CriteriaJudgment judgment;
        try
        {
            judgment = await judge.JudgeAsync(raw.Payload, criteria, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LlmRequestFailedException or LlmNotConfiguredException)
        {
            return false;
        }

        if (!judgment.Succeeded)
        {
            // Left for ExtractionJob to judge again.
            return false;
        }

        var dropProbability = provider.GetService<IOptions<CriteriaOptions>>()?.Value.DropProbability ?? new CriteriaOptions().DropProbability;
        var dropped = CriteriaDropRule.IsDrop(judgment.Verdicts, dropProbability);
        await store.SaveCheckAsync(new OfferCriteriaCheck(
            raw.Id,
            raw.ContentHash,
            dropped ? CriteriaCheckOutcome.Dropped : CriteriaCheckOutcome.Checked,
            ExtractionJob.VerdictsJson(judgment.Verdicts),
            dropped ? ExtractionJob.FailsHighProbabilityReason : null,
            judgment.Cost,
            timeProvider.GetUtcNow().ToUniversalTime()), cancellationToken).ConfigureAwait(false);
        return dropped;
    }

    /// <summary>The listing payload with <c>content</c> replaced by the page's content; every other field is kept.</summary>
    private static string? FullPayload(string listingPayload, string content)
    {
        try
        {
            if (JsonNode.Parse(listingPayload) is not JsonObject payload)
            {
                return null;
            }

            payload["content"] = content;
            return payload.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private const string PageCapReason = "page_cap_reached";

    /// <summary>The shortest time between two throttled progress writes of one source (#369).</summary>
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The live progress of one managed source's run (#369), written to its offer_sources row: the start, a write at most
    /// every <see cref="ProgressInterval"/> of the job's clock, one at each stage change and a final one. A failed write
    /// is logged by exception type only and never fails the source; cancellation propagates.
    /// </summary>
    private sealed class SourceProgress(IServiceScopeFactory scopes, TimeProvider time, ILogger logger, string archiveKey, string alias)
    {
        private System.Runtime.CompilerServices.StrongBox<int>? _pages;
        private string _stage = OfferSource.RunStageListing;
        private DateTimeOffset? _lastWrite;

        public int OffersScanned { get; set; }

        private int Pages => _pages is null ? 0 : Volatile.Read(ref _pages.Value);

        /// <summary>Counts the pages fetched from here on in the caller's async flow.</summary>
        public void CountPages() => _pages = FetchedPages.Begin();

        public Task StartAsync(CancellationToken cancellationToken) => SafelyAsync(async store =>
        {
            var now = Now();
            await store.StartRunAsync(archiveKey, now, cancellationToken).ConfigureAwait(false);
            await store.ReportProgressAsync(archiveKey, _stage, 0, null, 0, now, cancellationToken).ConfigureAwait(false);
            _lastWrite = now;
        }, cancellationToken);

        public Task WriteIfDueAsync(CancellationToken cancellationToken) =>
            _lastWrite is { } last && Now() - last < ProgressInterval ? Task.CompletedTask : WriteAsync(cancellationToken);

        public Task ChangeStageAsync(string stage, CancellationToken cancellationToken)
        {
            if (string.Equals(stage, _stage, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            _stage = stage;
            return WriteAsync(cancellationToken);
        }

        public Task WriteAsync(CancellationToken cancellationToken) => SafelyAsync(async store =>
        {
            var now = Now();
            _lastWrite = now;
            await store.ReportProgressAsync(archiveKey, _stage, Pages, null, OffersScanned, now, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        /// <summary>Ends the run on its row, after a cancellation: not on the cancelled token.</summary>
        public Task EndAsync() => SafelyAsync(store => store.EndRunAsync(archiveKey, CancellationToken.None), CancellationToken.None);

        private DateTimeOffset Now() => time.GetUtcNow().ToUniversalTime();

        private async Task SafelyAsync(Func<OfferSourceStore, Task> write, CancellationToken cancellationToken)
        {
            try
            {
                var scope = scopes.CreateAsyncScope();
                await using var lifetime = scope.ConfigureAwait(false);
                await write(scope.ServiceProvider.GetRequiredService<OfferSourceStore>()).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogProgressWriteFailed(logger, alias, exception.GetType().Name);
            }
        }
    }

    /// <summary>The offer pages left in one run, shared by every source of it.</summary>
    private sealed class PageBudget(int pages)
    {
        private int _left = pages;

        public bool TryTake()
        {
            if (_left <= 0)
            {
                return false;
            }

            _left--;
            return true;
        }
    }

    private SourceRunSummary BoardUnreadable(string name, int inserted, int updated, int unchanged, int failed, long started)
    {
        LogBoardUnreadable(logger, name, OfferSource.BoardUnreadableReason);
        var durationMs = Elapsed(started);
        LogSourceSaved(logger, name, inserted, updated, unchanged, failed, durationMs);
        return new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: false, FailureReason: OfferSource.BoardUnreadableReason);
    }

    /// <summary>Milliseconds since <paramref name="started"/>, a <see cref="TimeProvider.GetTimestamp"/> value.</summary>
    private double Elapsed(long started) => timeProvider.GetElapsedTime(started).TotalMilliseconds;

    /// <summary>The lowercase SHA-256 hex of the payload's UTF-8 bytes.</summary>
    private static string ContentHash(string payload) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} skipped entry {Entry}: {Reason}")]
    private static partial void LogEntrySkipped(ILogger logger, string source, string entry, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} skipped entry {Entry}: {Reason}")]
    private static partial void LogManagedEntrySkipped(ILogger logger, string source, int entry, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} kept entry {Entry} not fully read: {Reason}")]
    private static partial void LogOfferPageNotRead(ILogger logger, string source, int entry, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion source {Source} failed: {Reason}")]
    private static partial void LogManagedSourceFailed(ILogger logger, string source, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} can't be read any more: {Reason}")]
    private static partial void LogBoardUnreadable(ILogger logger, string source, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} skipped: {SkipReason}")]
    private static partial void LogSourceSkipped(ILogger logger, string source, string skipReason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion source {Source} failed ({ExceptionType})")]
    private static partial void LogSourceFailed(ILogger logger, string source, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} progress not written ({ExceptionType})")]
    private static partial void LogProgressWriteFailed(ILogger logger, string source, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} fetch started")]
    private static partial void LogSourceStarted(ILogger logger, string source);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} read {Entries} entries, {Parsed} parsed")]
    private static partial void LogEntriesRead(ILogger logger, string source, int entries, int parsed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} saved: {New} new, {Updated} updated, {Unchanged} unchanged, {Failed} failed in {DurationMs} ms")]
    private static partial void LogSourceSaved(ILogger logger, string source, int @new, int updated, int unchanged, int failed, double durationMs);
}
