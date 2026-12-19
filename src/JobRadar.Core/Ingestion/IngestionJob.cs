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
/// The outcome for one source. <see cref="SourceFailed"/> is true when the source threw; the counts then
/// hold what was processed before it did (all zero when it threw before yielding anything). <see cref="SkipReason"/>
/// is the reason code of a source that read nothing on purpose (all counts zero; not a failure), else null.
/// </summary>
public sealed record SourceRunSummary(string Source, int New, int Updated, int Unchanged, int Failed, bool SourceFailed, string? SkipReason = null);

/// <summary>
/// Pulls every enabled source from the <see cref="OfferSourceRegistry"/> and saves each offer through the
/// <see cref="IRawOfferStore"/>, resolved in a new DI scope per source (so no database is touched when no
/// source is enabled): new offers are inserted, offers with a new content hash are updated and
/// the rest are left unchanged. A source that throws is logged and marked failed; the others still run.
/// </summary>
public sealed partial class IngestionJob(
    OfferSourceRegistry registry,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<IngestionJob> logger) : IIngestionJob
{
    /// <inheritdoc />
    public async Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken)
    {
        var summaries = new List<SourceRunSummary>();
        string? fixture = null;
        foreach (var source in registry.GetEnabledSources())
        {
            var summary = await RunSourceAsync(source, cancellationToken).ConfigureAwait(false);
            summaries.Add(summary);
            if (fixture is null && string.Equals(source.Settings?.Kind, FixtureOfferSource.KindName, StringComparison.OrdinalIgnoreCase))
            {
                fixture = summary.SkipReason ?? IngestionRunSummary.FixtureIngested;
            }
        }

        return new IngestionRunSummary(summaries) { Fixture = fixture ?? IngestionRunSummary.FixtureOff };
    }

    private async Task<SourceRunSummary> RunSourceAsync(ConfiguredSource configured, CancellationToken cancellationToken)
    {
        var name = configured.Name;
        int inserted = 0, updated = 0, unchanged = 0, failed = 0;
        try
        {
            // Created inside the failure boundary: a source that can't be built fails alone.
            var source = configured.Create();
            if (source.SkipReason() is { } skipReason)
            {
                LogSourceSkipped(logger, name, skipReason);
                return new SourceRunSummary(name, 0, 0, 0, 0, SourceFailed: false, skipReason);
            }

            var scope = scopes.CreateAsyncScope();
            await using var scopeLifetime = scope.ConfigureAwait(false);
            var store = scope.ServiceProvider.GetRequiredService<IRawOfferStore>();
            await foreach (var item in source.FetchAsync(cancellationToken).ConfigureAwait(false))
            {
                if (item.Offer is not { } offer)
                {
                    failed++;
                    LogEntrySkipped(logger, name, item.FailedEntry ?? string.Empty, item.FailureReason ?? string.Empty);
                    continue;
                }

                var raw = new RawOffer(name, offer.ExternalId, timeProvider.GetUtcNow().ToUniversalTime(), offer.Payload, ContentHash(offer.Payload));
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
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogSourceFailed(logger, name, exception.GetType().Name);
            var partial = new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: true);
            LogSourceSummary(logger, name, partial.New, partial.Updated, partial.Unchanged, partial.Failed);
            return partial;
        }

        LogSourceSummary(logger, name, inserted, updated, unchanged, failed);
        return new SourceRunSummary(name, inserted, updated, unchanged, failed, SourceFailed: false);
    }

    /// <summary>The lowercase SHA-256 hex of the payload's UTF-8 bytes.</summary>
    private static string ContentHash(string payload) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ingestion source {Source} skipped entry {Entry}: {Reason}")]
    private static partial void LogEntrySkipped(ILogger logger, string source, string entry, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source} skipped: {SkipReason}")]
    private static partial void LogSourceSkipped(ILogger logger, string source, string skipReason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion source {Source} failed ({ExceptionType})")]
    private static partial void LogSourceFailed(ILogger logger, string source, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ingestion source {Source}: {New} new, {Updated} updated, {Unchanged} unchanged, {Failed} failed")]
    private static partial void LogSourceSummary(ILogger logger, string source, int @new, int updated, int unchanged, int failed);
}
