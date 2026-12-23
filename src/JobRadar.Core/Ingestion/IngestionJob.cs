using System.Security.Cryptography;
using System.Text;
using JobRadar.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
/// read: recorded as failed, but not a <see cref="SourceFailed"/> that stops the run (#267); else null.
/// </summary>
public sealed record SourceRunSummary(string Source, int New, int Updated, int Unchanged, int Failed, bool SourceFailed, string? SkipReason = null, string? FailureReason = null);

/// <summary>
/// Pulls every enabled source from the <see cref="OfferSourceRegistry"/> and saves each offer through the
/// <see cref="IRawOfferStore"/>, resolved in a new DI scope per source: new offers are inserted, offers with a new
/// content hash are updated and the rest are left unchanged. A source that throws is logged and marked failed;
/// the others still run. A managed Board source that throws, yields only unparsable entries, or yields nothing although
/// offers were archived under its key before is <see cref="OfferSource.BoardUnreadableReason"/> instead. Only scheduled runs and run-now runs read or record results in the managed source store.
/// </summary>
public sealed partial class IngestionJob(
    OfferSourceRegistry registry,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<IngestionJob> logger) : IIngestionJob
{
    private const string ManagedFailureReason = "source_failed";

    /// <inheritdoc />
    public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken) => RunAsync(false, cancellationToken);

    /// <inheritdoc />
    public async Task<IngestionRunSummary> RunAsync(bool includeManagedSources, CancellationToken cancellationToken)
    {
        var managed = includeManagedSources ? await ManagedSourcesAsync(cancellationToken).ConfigureAwait(false) : [];
        return await RunSourcesAsync(registry.GetEnabledSources(), managed, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IngestionRunSummary> RunManagedSourceAsync(string archiveKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        // The same snapshot as a scheduled run, so the source keeps the managed-N alias it has there.
        var managed = (await ManagedSourcesAsync(cancellationToken).ConfigureAwait(false))
            .Where(s => string.Equals(s.Name, archiveKey, StringComparison.Ordinal))
            .ToList();
        return await RunSourcesAsync([], managed, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ConfiguredSource>> ManagedSourcesAsync(CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using var lifetime = scope.ConfigureAwait(false);
        return await registry.GetEnabledManagedSourcesAsync(scope.ServiceProvider.GetRequiredService<OfferSourceStore>(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IngestionRunSummary> RunSourcesAsync(
        IReadOnlyList<ConfiguredSource> configured, IReadOnlyList<ConfiguredSource> managed, CancellationToken cancellationToken)
    {
        var summaries = new List<SourceRunSummary>();
        string? fixture = null;
        foreach (var source in configured)
        {
            var summary = await RunSourceAsync(source, cancellationToken).ConfigureAwait(false);
            summaries.Add(summary);
            if (fixture is null && string.Equals(source.Settings?.Kind, FixtureOfferSource.KindName, StringComparison.OrdinalIgnoreCase))
            {
                fixture = summary.SkipReason ?? IngestionRunSummary.FixtureIngested;
            }
        }

        foreach (var source in managed)
        {
            var summary = await RunSourceAsync(source, cancellationToken).ConfigureAwait(false);
            var completed = timeProvider.GetUtcNow().ToUniversalTime();
            var reason = summary.FailureReason ?? (summary.SourceFailed ? ManagedFailureReason : null);
            var result = new OfferSourceFetchResult(completed,
                reason is null ? OfferSourceFetchStatus.Succeeded : OfferSourceFetchStatus.Failed,
                summary.New + summary.Updated + summary.Unchanged,
                reason);
            var scope = scopes.CreateAsyncScope();
            await using var lifetime = scope.ConfigureAwait(false);
            await scope.ServiceProvider.GetRequiredService<OfferSourceStore>()
                .RecordFetchResultAsync(source.Name, result, cancellationToken).ConfigureAwait(false);
            summaries.Add(summary);
        }

        return new IngestionRunSummary(summaries) { Fixture = fixture ?? IngestionRunSummary.FixtureOff };
    }

    private async Task<SourceRunSummary> RunSourceAsync(ConfiguredSource configured, CancellationToken cancellationToken)
    {
        var managed = configured.ManagedLogName is not null;
        var board = managed && string.Equals(configured.Kind, OfferSource.BoardKind, StringComparison.Ordinal);
        var name = configured.ManagedLogName ?? configured.Name;
        int inserted = 0, updated = 0, unchanged = 0, failed = 0, ordinal = 0;
        try
        {
            // Created inside the failure boundary: a source that can't be built fails alone.
            var source = configured.Create();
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
                switch (await store.SaveAsync(raw, cancellationToken).ConfigureAwait(false))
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

            // A board that read offers before and now matches nothing, or whose every entry failed, changed its layout.
            if (board && inserted + updated + unchanged == 0
                && (ordinal > 0 || await scope.ServiceProvider.GetRequiredService<OfferSourceStore>()
                    .HasArchivedOffersAsync(configured.Name, cancellationToken).ConfigureAwait(false)))
            {
                return BoardUnreadable(name, 0, 0, 0, failed);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (board)
            {
                return BoardUnreadable(name, inserted, updated, unchanged, failed);
            }

            if (managed)
            {
                LogManagedSourceFailed(logger, name, ManagedFailureReason);
            }
            else
            {
                LogSourceFailed(logger, name, exception.GetType().Name);
            }

            var partial = new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: true);
            LogSourceSummary(logger, name, partial.New, partial.Updated, partial.Unchanged, partial.Failed);
            return partial;
        }

        LogSourceSummary(logger, name, inserted, updated, unchanged, failed);
        return new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: false);
    }

    private SourceRunSummary BoardUnreadable(string name, int inserted, int updated, int unchanged, int failed)
    {
        LogBoardUnreadable(logger, name, OfferSource.BoardUnreadableReason);
        LogSourceSummary(logger, name, inserted, updated, unchanged, failed);
        return new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: false, FailureReason: OfferSource.BoardUnreadableReason);
    }

    /// <summary>The lowercase SHA-256 hex of the payload's UTF-8 bytes.</summary>
    private static string ContentHash(string payload) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} skipped entry {Entry}: {Reason}")]
    private static partial void LogEntrySkipped(ILogger logger, string source, string entry, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} skipped entry {Entry}: {Reason}")]
    private static partial void LogManagedEntrySkipped(ILogger logger, string source, int entry, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion source {Source} failed: {Reason}")]
    private static partial void LogManagedSourceFailed(ILogger logger, string source, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} can't be read any more: {Reason}")]
    private static partial void LogBoardUnreadable(ILogger logger, string source, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} skipped: {SkipReason}")]
    private static partial void LogSourceSkipped(ILogger logger, string source, string skipReason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion source {Source} failed ({ExceptionType})")]
    private static partial void LogSourceFailed(ILogger logger, string source, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source}: {New} new, {Updated} updated, {Unchanged} unchanged, {Failed} failed")]
    private static partial void LogSourceSummary(ILogger logger, string source, int @new, int updated, int unchanged, int failed);
}
