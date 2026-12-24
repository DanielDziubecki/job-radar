using System.Diagnostics;
using System.Runtime.ExceptionServices;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ingestion;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Pipeline;

/// <summary>
/// The daily pipeline: ingestion, extraction, deduplication, ranking (hard filter and scoring), digest composition
/// and delivery, in that order. Runs must not overlap: the worker's scheduler and its run-now service take one lock.
/// </summary>
public interface IDailyPipeline
{
    /// <summary>
    /// Runs every stage in order and stops at the first that fails; a failure is reported in the summary, not
    /// thrown. <paramref name="deadline"/> is the instant the digest should be delivered by.
    /// </summary>
    Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken);

    /// <summary>
    /// Runs every stage as <see cref="RunAsync(DateTimeOffset, CancellationToken)"/> does, with <paramref name="options"/>:
    /// a preview ranks but writes no digest rows, and a batch restricts the digest to one rehearsal batch and fails the
    /// Extraction or Ranking stage (<see cref="DailyPipeline.DeferredErrorType"/>) when an offer was deferred.
    /// </summary>
    Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, PipelineRunOptions options, CancellationToken cancellationToken) =>
        RunAsync(deadline, cancellationToken);
}

/// <summary>
/// How one run composes: <see cref="Preview"/> ranks and selects but records no digest (Digest and Delivery are
/// Skipped with <see cref="DailyPipeline.PreviewReason"/>), and <see cref="Batch"/> (a rehearsal id, see
/// <see cref="RehearsalBatch"/>) restricts the selection to that batch's offers.
/// </summary>
public sealed record PipelineRunOptions(bool Preview = false, string? Batch = null)
{
    /// <summary>Fetches managed sources; enabled only by the scheduled worker.</summary>
    public bool IncludeManagedSources { get; init; }

    /// <summary>
    /// A run-now of one managed source (its archive key): Ingestion reads only that source (no configured source and no
    /// other managed one), and Extraction (with its criteria judge) and Ranking are limited to offers stored under that
    /// key. Deduplication still runs over every offer. Null for a full run. The worker sets it with <see cref="Preview"/>.
    /// </summary>
    public string? ManagedSourceKey { get; init; }

    /// <summary>A normal run: publishes a digest of every eligible offer.</summary>
    public static PipelineRunOptions Default { get; } = new();
}

/// <summary>The stages of a run, in the order they run.</summary>
public enum PipelineStage
{
    /// <summary>Pulls raw offers from every enabled source.</summary>
    Ingestion,

    /// <summary>Extracts typed offers with the LLM.</summary>
    Extraction,

    /// <summary>Groups duplicate offers (exact keys, then embeddings).</summary>
    Deduplication,

    /// <summary>Applies the hard filter and scores the rest with the LLM.</summary>
    Ranking,

    /// <summary>Composes and records the digest.</summary>
    Digest,

    /// <summary>Delivers the digest through the <see cref="IDigestSender"/>.</summary>
    Delivery,
}

/// <summary>What happened to a stage in a run.</summary>
public enum PipelineStageStatus
{
    /// <summary>An earlier stage failed, so this one did not run.</summary>
    NotRun,

    /// <summary>The stage finished.</summary>
    Succeeded,

    /// <summary>The stage threw, or (ingestion) a source failed.</summary>
    Failed,

    /// <summary>
    /// This private stage (ranking, digest, delivery) did not run on purpose: the private-data guard was closed, or there
    /// is no profile (<see cref="PipelineStageOutcome.SkipReason"/> is <see cref="DailyPipeline.NoProfileReason"/>), or
    /// (delivery only) file delivery is off (<see cref="DailyPipeline.DeliveryDisabledReason"/>).
    /// </summary>
    Skipped,
}

/// <summary>One stage's outcome: its status, how long it took, the LLM cost it reported (0 when none) and, when it failed, why.</summary>
public sealed record PipelineStageOutcome(PipelineStage Stage, PipelineStageStatus Status, TimeSpan Duration, decimal CostUsd, string? ErrorType)
{
    /// <summary>Why a <see cref="PipelineStageStatus.Skipped"/> stage was skipped for a reason other than a closed guard; else null.</summary>
    public string? SkipReason { get; init; }
}

/// <summary>
/// The offers the hard filters rejected before scoring in a run's completed Ranking stage: how many and their ids,
/// ascending. Content-free: no offer or filter text. Empty when Ranking was skipped, did not run or failed.
/// </summary>
public sealed record HardFilterRejectionReport(int Count, IReadOnlyList<long> OfferIds)
{
    /// <summary>No rejection.</summary>
    public static HardFilterRejectionReport Empty { get; } = new(0, []);

    /// <summary>Equal when the counts and the ids (in order) are equal.</summary>
    public bool Equals(HardFilterRejectionReport? other) =>
        other is not null && Count == other.Count && OfferIds.SequenceEqual(other.OfferIds);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Count, OfferIds.Count);
}

/// <summary>
/// The outcome of one run: every stage (in order), the run's total cost (extraction + deduplication + ranking), the
/// composed digest's id and the delivered path when it got that far, whether it was delivered by the file sink, and
/// whether it was on time: delivered by the deadline, or, with file delivery off, published (committed) by it (false
/// when it was neither). When a cost-bearing stage threw before reporting its
/// cost, <see cref="TotalCostUsd"/> is only the subtotal of the stages that reported one and
/// <see cref="CostComplete"/> is false.
/// </summary>
public sealed record PipelineRunSummary(
    IReadOnlyList<PipelineStageOutcome> Stages,
    decimal TotalCostUsd,
    long? DigestId,
    string? DeliveredPath,
    bool Delivered,
    bool OnTime,
    DateTimeOffset Deadline)
{
    /// <summary>
    /// False when a cost-bearing stage (extraction, deduplication or ranking) threw before reporting its cost, so it
    /// may have spent money <see cref="TotalCostUsd"/> does not include.
    /// </summary>
    public bool CostComplete { get; init; } = true;

    /// <summary>
    /// The offers the hard filters rejected before scoring, from a Ranking stage that completed; empty otherwise.
    /// </summary>
    public HardFilterRejectionReport HardFilterRejections { get; init; } = HardFilterRejectionReport.Empty;

    /// <summary>
    /// The content-free outcome of the Fixture sources (<see cref="IngestionRunSummary.Fixture"/>); <c>off</c> when the
    /// ingestion stage did not report one.
    /// </summary>
    public string Fixture { get; init; } = IngestionRunSummary.FixtureOff;

    /// <summary>In a preview run, the offer ids the digest would list, in order; empty otherwise.</summary>
    public IReadOnlyList<long> PreviewOfferIds { get; init; } = [];

    /// <summary>
    /// The ranking input mode of the run's snapshot when its Ranking stage completed: CV-backed under a valid cost
    /// approval, or the fallback input. Null when Ranking did not complete (closed guard, no profile, a failure).
    /// </summary>
    public RankingInputMode? RankingInputMode { get; init; }

    /// <summary>
    /// The early stop of the run's Extraction stage (<see cref="ExtractionRunSummary.StopFailureCode"/>) with the archive
    /// keys of the streak's offers; null when extraction was not stopped or did not complete.
    /// </summary>
    public ExtractionStop? ExtractionStop { get; init; }

    /// <summary>The outcome of <paramref name="stage"/>.</summary>
    public PipelineStageOutcome this[PipelineStage stage] => Stages.Single(s => s.Stage == stage);
}

/// <summary>An extraction run stopped early: the failure code of the streak and the distinct archive keys of its offers.</summary>
public sealed record ExtractionStop(string FailureCode, IReadOnlyList<string> SourceKeys);

/// <summary>
/// Runs the stages inside one <c>pipeline.run</c> span, each in a child span <c>pipeline.&lt;stage&gt;</c> tagged with
/// <see cref="StageTag"/>, <see cref="CostTag"/> (0 for stages that call no model) and, when it failed, its error
/// type. A stage fails when its job throws; ingestion also fails when any source failed. A failed stage is logged
/// at Error and the later stages do not run, so nothing is delivered. The digest is published in the app when its
/// transaction commits. With <see cref="DigestDeliveryOptions.Enabled"/> false (the default) the Delivery stage is
/// <see cref="PipelineStageStatus.Skipped"/> with <see cref="DeliveryDisabledReason"/>, no sender is called, and the
/// commit instant (<see cref="ComposedDigest.PublishedAt"/>) is compared with the deadline. With it true the clock is
/// read as soon as the sender returns, and that instant is compared with the deadline. Either way logging and span
/// export afterwards never make a run late. A cost-bearing stage that throws leaves the run's cost marked incomplete. After deduplication the
/// <see cref="PrivateDataGuard"/> is evaluated: while it is closed, ranking, digest and delivery are
/// <see cref="PipelineStageStatus.Skipped"/>, nothing private is read or written, and the run is not a failure (the run
/// span carries <see cref="PrivateDataTag"/> with the reason code and an Unset status); it is also evaluated at the start
/// of the run, and a run that starts closed skips them the same way. With the guard open at the start, the run's one
/// <see cref="ProfileSnapshot"/> (<see cref="IProfileSnapshotSource"/>: the cost approval, CV and score version) is taken
/// before the first stage, and the Ranking stage passes it to ranking and composition (a failure to take it fails that
/// stage); with no profile at all, Ranking, Digest and Delivery are Skipped with
/// <see cref="NoProfileReason"/>, logged at Information, and the run is not a failure. Logs and spans carry stage
/// names, counts, costs, ids, reason codes and exception types, never offer or profile text. A source that failed fails
/// the Ingestion stage (<see cref="SourceFailedErrorType"/>) after every source was read; a Board source recorded as
/// <see cref="Storage.OfferSource.BoardUnreadableReason"/> doesn't, so the later stages run without it (#267). An extraction
/// stopped early (#424) is reported as <see cref="PipelineRunSummary.ExtractionStop"/>; the stage still succeeds. In a scheduled
/// run (managed sources, no <see cref="PipelineRunOptions.ManagedSourceKey"/>) each managed source in the streak whose row is
/// Succeeded at that moment is recorded Failed with <see cref="ExtractionStoppedReason"/>, its offer counts kept.
/// </summary>
public sealed partial class DailyPipeline(
    PrivateDataGuard guard,
    IIngestionJob ingestion,
    IExtractionJob extraction,
    IDeduplicationJob deduplication,
    IProfileSnapshotSource profiles,
    IRankingJob ranking,
    IDigestComposer composer,
    IDigestSender sender,
    IOptions<DigestDeliveryOptions> delivery,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<DailyPipeline> logger) : IDailyPipeline
{
    /// <summary>The failure reason recorded on a managed source whose offers formed the streak that stopped extraction.</summary>
    public const string ExtractionStoppedReason = "extraction_stopped";

    /// <summary>The name of the run's span.</summary>
    public const string RunSpanName = "pipeline.run";

    /// <summary>The span tag holding the stage name.</summary>
    public const string StageTag = "jobradar.pipeline.stage";

    /// <summary>The span tag holding the cost in USD (a stage's, or the run's total).</summary>
    public const string CostTag = "jobradar.pipeline.cost_usd";

    /// <summary>The span tag on <c>pipeline.run</c> saying whether the digest was delivered by the deadline.</summary>
    public const string OnTimeTag = "jobradar.pipeline.on_time";

    /// <summary>
    /// The span tag on <c>pipeline.run</c> saying whether its cost is complete: false when a cost-bearing stage threw
    /// before reporting its cost, so the run's cost is only the subtotal of the stages that reported one.
    /// </summary>
    public const string CostCompleteTag = "jobradar.pipeline.cost_complete";

    /// <summary>The span tag holding a failed stage's error type.</summary>
    public const string ErrorTypeTag = "error.type";

    /// <summary>
    /// The span tag on <c>pipeline.run</c> holding the private-data guard's reason code when it was closed (so the
    /// private stages were skipped); absent when the guard was open or the run stopped before the check.
    /// </summary>
    public const string PrivateDataTag = "jobradar.pipeline.private_data_locked";

    /// <summary>The skip reason of the private stages when there is neither an owner_profile row nor a profile file.</summary>
    public const string NoProfileReason = "no profile";

    /// <summary>The skip reason of the Digest and Delivery stages in a preview run, which records no digest.</summary>
    public const string PreviewReason = "preview";

    /// <summary>The skip reason of the Delivery stage when file delivery is off (<see cref="DigestDeliveryOptions.Enabled"/>).</summary>
    public const string DeliveryDisabledReason = "delivery disabled";

    /// <summary>The span tag on <c>pipeline.run</c> holding why the private stages were skipped with the guard open.</summary>
    public const string SkipReasonTag = "jobradar.pipeline.skip_reason";

    /// <summary>
    /// The error type of the Extraction or Ranking stage of a batch run (<see cref="PipelineRunOptions.Batch"/>) in which an
    /// LLM request failed and an offer was deferred: the run neither previews nor publishes a partial selection.
    /// </summary>
    public const string DeferredErrorType = "Deferred";

    /// <summary>The error type of an ingestion stage that failed because a source failed.</summary>
    public const string SourceFailedErrorType = "SourceFailed";

    /// <summary>The span name of <paramref name="stage"/>.</summary>
    public static string SpanName(PipelineStage stage) => "pipeline." + StageName(stage);

    /// <summary>The lowercase name of <paramref name="stage"/>, as tagged and logged.</summary>
    public static string StageName(PipelineStage stage) => stage.ToString().ToLowerInvariant();

    /// <inheritdoc />
    public Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken) =>
        RunAsync(deadline, PipelineRunOptions.Default, cancellationToken);

    /// <inheritdoc />
    public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, PipelineRunOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var run = JobRadarActivitySources.ActivitySource.StartActivity(RunSpanName);
        var runStarted = timeProvider.GetTimestamp();
        var outcomes = new List<PipelineStageOutcome>();
        long? digestId = null;
        string? path = null;
        ComposedDigest? digest = null;
        DateTimeOffset? deliveredAt = null;
        var publishedOnly = false;
        var rejections = HardFilterRejectionReport.Empty;
        var fixture = IngestionRunSummary.FixtureOff;
        IReadOnlyList<long> previewIds = [];
        var previewed = false;
        RankingInputMode? inputMode = null;
        ExtractionStop? extractionStop = null;

        // The run's one snapshot is resolved at its start, before any stage: the cost approval, the CV and the score
        // version are fixed here, so an approval recorded, an expiry or a CV replacement during ingestion, extraction or
        // deduplication takes effect from the next run. Only with the guard open; a failure is reported by the Ranking
        // stage, as before.
        var atStart = guard.Evaluate();
        ProfileSnapshot? profile = null;
        ExceptionDispatchInfo? snapshotError = null;
        if (atStart.IsOpen)
        {
            try
            {
                profile = await profiles.TakeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
            {
                snapshotError = ExceptionDispatchInfo.Capture(exception);
            }
        }

        var ok = await StageAsync(PipelineStage.Ingestion, outcomes, async () =>
        {
            var summary = options.ManagedSourceKey is { } key
                ? await ingestion.RunManagedSourceAsync(key, cancellationToken).ConfigureAwait(false)
                : await ingestion.RunAsync(options.IncludeManagedSources, cancellationToken).ConfigureAwait(false);
            fixture = summary.Fixture;
            foreach (var source in summary.Sources)
            {
                if (!source.SourceFailed && source.FailureReason is { } reason)
                {
                    LogSourceUnreadable(logger, StageName(PipelineStage.Ingestion), source.Source, reason);
                }
            }

            var failed = summary.Sources.Where(s => s.SourceFailed).Select(s => s.Source).ToList();
            if (failed.Count > 0)
            {
                foreach (var source in failed)
                {
                    LogSourceFailed(logger, StageName(PipelineStage.Ingestion), source);
                }

                return StageResult.Fail(SourceFailedErrorType);
            }

            return StageResult.Ok(0m);
        }, cancellationToken).ConfigureAwait(false)
            && await StageAsync(PipelineStage.Extraction, outcomes, async () =>
            {
                var extracted = options.ManagedSourceKey is { } key
                    ? await extraction.RunAsync(key, cancellationToken).ConfigureAwait(false)
                    : await extraction.RunAsync(cancellationToken).ConfigureAwait(false);
                if (extracted.StopFailureCode is { } stopCode)
                {
                    extractionStop = new ExtractionStop(stopCode, extracted.StopSourceKeys);
                    if (options.IncludeManagedSources && options.ManagedSourceKey is null)
                    {
                        await RecordExtractionStoppedAsync(extracted.StopSourceKeys, cancellationToken).ConfigureAwait(false);
                    }
                }

                return options.Batch is not null && extracted.Deferred > 0
                    ? StageResult.Fail(DeferredErrorType, extracted.TotalCostUsd)
                    : StageResult.Ok(extracted.TotalCostUsd);
            }, cancellationToken).ConfigureAwait(false)
            && await StageAsync(PipelineStage.Deduplication, outcomes, async () =>
                StageResult.Ok((await deduplication.RunAsync(cancellationToken).ConfigureAwait(false)).TotalCostUsd), cancellationToken).ConfigureAwait(false);

        // The guard is evaluated for every run, after the stages that hold no private data and before any that do.
        PrivateDataLockReason? locked = null;
        var noProfile = false;
        if (ok)
        {
            // Closed now, or closed at the start (so no snapshot was taken): the private stages don't run.
            var decision = guard.Evaluate();
            if (!decision.IsOpen)
            {
                locked = decision.Reason;
            }
            else if (!atStart.IsOpen)
            {
                locked = atStart.Reason;
            }
        }

        if (locked is { } reason)
        {
            foreach (var stage in (PipelineStage[])[PipelineStage.Ranking, PipelineStage.Digest, PipelineStage.Delivery])
            {
                outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.Skipped, TimeSpan.Zero, 0m, null));
            }

            var reasonCode = reason.ToString();
            run?.SetTag(PrivateDataTag, reasonCode);
            var lockedMs = RunMs(runStarted);
            LogPrivateStagesSkipped(logger, reasonCode, lockedMs);
        }
        else
        {
            ok = ok
            && await StageAsync(PipelineStage.Ranking, outcomes, async () =>
            {
                // The run's one snapshot, taken at its start: ranking and composition both use it, whatever is saved meanwhile.
                snapshotError?.Throw();
                if (profile is null)
                {
                    noProfile = true;
                    return StageResult.Skip(NoProfileReason);
                }

                var ranked = options.ManagedSourceKey is { } key
                    ? await ranking.RunAsync(profile, key, cancellationToken).ConfigureAwait(false)
                    : await ranking.RunAsync(profile, cancellationToken).ConfigureAwait(false);
                rejections = new HardFilterRejectionReport(ranked.RejectedOfferIds.Count, ranked.RejectedOfferIds);
                inputMode = profile.InputMode;
                // A batch run selects from a complete ranking only: an offer deferred now could be scored by the next
                // run and change the selection, so a preview would not match the publication that follows it.
                return options.Batch is not null && ranked.Deferred > 0
                    ? StageResult.Fail(DeferredErrorType, ranked.TotalCostUsd)
                    : StageResult.Ok(ranked.TotalCostUsd);
            }, cancellationToken).ConfigureAwait(false);
            if (noProfile)
            {
                ok = false;
                foreach (var stage in (PipelineStage[])[PipelineStage.Digest, PipelineStage.Delivery])
                {
                    outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.Skipped, TimeSpan.Zero, 0m, null) { SkipReason = NoProfileReason });
                }

                run?.SetTag(SkipReasonTag, NoProfileReason);
                var noProfileMs = RunMs(runStarted);
                LogNoProfileSkipped(logger, NoProfileReason, noProfileMs);
            }

            ok = ok
            && await StageAsync(PipelineStage.Digest, outcomes, async () =>
            {
                var snapshot = profile ?? throw new InvalidOperationException("No profile snapshot was taken.");
                if (options.Preview)
                {
                    // Ranked and selected, nothing recorded: the batch stays eligible for a later publication.
                    previewIds = await composer.PreviewAsync(snapshot, options.Batch, cancellationToken).ConfigureAwait(false);
                    previewed = true;
                    return StageResult.Skip(PreviewReason);
                }

                digest = await composer.ComposeAsync(snapshot, options.Batch, cancellationToken).ConfigureAwait(false);
                digestId = digest.DigestId;
                return StageResult.Ok(0m);
            }, cancellationToken).ConfigureAwait(false)
            && await StageAsync(PipelineStage.Delivery, outcomes, async () =>
            {
                var composed = digest ?? throw new InvalidOperationException("No digest was composed.");
                if (!delivery.Value.Enabled)
                {
                    // Published in the app at the commit; nothing is sent.
                    publishedOnly = true;
                    return StageResult.Skip(DeliveryDisabledReason);
                }

                try
                {
                    path = await sender.SendAsync(composed, cancellationToken).ConfigureAwait(false);
                    deliveredAt = timeProvider.GetUtcNow();
                }
                catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
                {
                    var setting = exception is DigestNotConfiguredException missing ? missing.Setting : string.Empty;
                    LogDeliveryFailed(logger, composed.DigestId, exception.GetType().Name, setting);
                    throw;
                }

                return StageResult.Ok(0m);
            }, cancellationToken).ConfigureAwait(false);
            if (previewed)
            {
                outcomes.Add(new PipelineStageOutcome(PipelineStage.Delivery, PipelineStageStatus.Skipped, TimeSpan.Zero, 0m, null) { SkipReason = PreviewReason });
                var previewMs = RunMs(runStarted);
                LogPreviewed(logger, previewIds.Count, previewMs);
            }
        }

        foreach (var stage in Enum.GetValues<PipelineStage>().Skip(outcomes.Count))
        {
            outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.NotRun, TimeSpan.Zero, 0m, null));
        }

        var total = outcomes.Where(o => IsCostBearing(o.Stage)).Sum(o => o.CostUsd);
        // A stage failed for a deferred offer reported its cost before failing.
        var costComplete = !outcomes.Any(o => o.Status == PipelineStageStatus.Failed && IsCostBearing(o.Stage) && o.ErrorType != DeferredErrorType);
        run?.SetTag(CostTag, (double)total);
        run?.SetTag(CostCompleteTag, costComplete);
        var onTime = false;
        // A locked run, or one with no profile, is neither delivered nor on time, and not a failure: the private stages
        // were skipped on purpose.
        var skipped = locked is not null || noProfile || previewed;
        var runMs = RunMs(runStarted);
        if (!skipped && publishedOnly && digest is { } published)
        {
            onTime = published.PublishedAt <= deadline;
            if (onTime)
            {
                LogPublishedOnTime(logger, published.DigestId, deadline, runMs, total);
            }
            else
            {
                LogPublishedLate(logger, published.DigestId, deadline, published.PublishedAt, runMs, total);
            }
        }
        else if (!skipped && ok)
        {
            var finishedAt = deliveredAt ?? timeProvider.GetUtcNow();
            onTime = finishedAt <= deadline;
            if (onTime)
            {
                LogOnTime(logger, digestId ?? 0, deadline, runMs, total);
            }
            else
            {
                LogLate(logger, digestId ?? 0, deadline, finishedAt, runMs, total);
            }
        }
        else if (!skipped)
        {
            var failed = outcomes.First(o => o.Status == PipelineStageStatus.Failed);
            run?.SetStatus(ActivityStatusCode.Error, StageName(failed.Stage));
            LogNotDelivered(logger, StageName(failed.Stage), failed.ErrorType ?? string.Empty, runMs, total, costComplete);
        }

        run?.SetTag(OnTimeTag, onTime);
        return new PipelineRunSummary(outcomes, total, digestId, path, ok && !skipped && !publishedOnly, onTime, deadline) { CostComplete = costComplete, HardFilterRejections = rejections, Fixture = fixture, PreviewOfferIds = previewIds, RankingInputMode = inputMode, ExtractionStop = extractionStop };
    }

    /// <summary>
    /// Records Failed/<see cref="ExtractionStoppedReason"/> on each managed source (<c>src-…</c> key) of <paramref name="keys"/>
    /// whose row is Succeeded now, keeping its offers read and saved; an ingestion failure of this run stays as it is.
    /// </summary>
    private async Task RecordExtractionStoppedAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        var managed = keys.Where(k => k.StartsWith(OfferSource.ArchiveKeyPrefix, StringComparison.Ordinal)).ToList();
        if (managed.Count == 0)
        {
            return;
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<OfferSourceStore>();
            var rows = await store.ListAsync(cancellationToken).ConfigureAwait(false);
            var at = timeProvider.GetUtcNow().ToUniversalTime();
            foreach (var row in rows.Where(r => managed.Contains(r.ArchiveKey, StringComparer.Ordinal) && r.LastStatus == OfferSourceFetchStatus.Succeeded))
            {
                var result = new OfferSourceFetchResult(at, OfferSourceFetchStatus.Failed, row.OffersRead ?? 0, ExtractionStoppedReason) { OffersSaved = row.OffersSaved };
                await store.RecordFetchResultAsync(row.ArchiveKey, result, cancellationToken).ConfigureAwait(false);
                LogExtractionStoppedRecorded(logger, row.Id, ExtractionStoppedReason);
            }
        }
    }

    /// <summary>Runs one stage in its span, records its outcome and returns whether it succeeded.</summary>
    private async Task<bool> StageAsync(
        PipelineStage stage,
        List<PipelineStageOutcome> outcomes,
        Func<Task<StageResult>> body,
        CancellationToken cancellationToken)
    {
        var name = StageName(stage);
        using var span = JobRadarActivitySources.ActivitySource.StartActivity(SpanName(stage));
        span?.SetTag(StageTag, name);
        LogStageStarted(logger, name);
        var started = timeProvider.GetTimestamp();
        StageResult result;
        try
        {
            result = await body().ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
        {
            // A stage cancelled by a token of its own (a timeout) is a failed stage; only the caller's cancellation
            // propagates.
            result = StageResult.Fail(exception.GetType().Name);
            LogStageFailed(logger, name, result.ErrorType ?? string.Empty);
        }

        var duration = timeProvider.GetElapsedTime(started);
        span?.SetTag(CostTag, (double)result.CostUsd);
        if (result.SkipReason is { } skipReason)
        {
            outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.Skipped, duration, result.CostUsd, null) { SkipReason = skipReason });
            return false;
        }

        if (result.ErrorType is { } errorType)
        {
            span?.SetTag(ErrorTypeTag, errorType);
            span?.SetStatus(ActivityStatusCode.Error, errorType);
            outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.Failed, duration, result.CostUsd, errorType));
            return false;
        }

        LogStageSucceeded(logger, name, duration.TotalMilliseconds, result.CostUsd);
        outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.Succeeded, duration, result.CostUsd, null));
        return true;
    }

    /// <summary>The run's elapsed milliseconds since <paramref name="runStarted"/>, a <see cref="TimeProvider.GetTimestamp"/> value.</summary>
    private double RunMs(long runStarted) => timeProvider.GetElapsedTime(runStarted).TotalMilliseconds;

    private static bool IsCostBearing(PipelineStage stage) =>
        stage is PipelineStage.Extraction or PipelineStage.Deduplication or PipelineStage.Ranking;

    private static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    private sealed record StageResult(decimal CostUsd, string? ErrorType, string? SkipReason = null)
    {
        public static StageResult Ok(decimal cost) => new(cost, null);

        public static StageResult Fail(string errorType, decimal cost = 0m) => new(cost, errorType);

        public static StageResult Skip(string reason) => new(0m, null, reason);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Managed source {SourceId} recorded Failed: {Reason}")]
    private static partial void LogExtractionStoppedRecorded(ILogger logger, long sourceId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline preview selected {OfferCount} offers in {DurationMs} ms; no digest recorded or delivered")]
    private static partial void LogPreviewed(ILogger logger, int offerCount, double durationMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline run skipped ranking, digest and delivery: {SkipReason} in {DurationMs} ms")]
    private static partial void LogNoProfileSkipped(ILogger logger, string skipReason, double durationMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline run skipped ranking, digest and delivery: private data is locked ({PrivateDataReason}) in {DurationMs} ms")]
    private static partial void LogPrivateStagesSkipped(ILogger logger, string privateDataReason, double durationMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline stage {Stage} started")]
    private static partial void LogStageStarted(ILogger logger, string stage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline stage {Stage} succeeded in {DurationMs} ms; cost {CostUsd} USD")]
    private static partial void LogStageSucceeded(ILogger logger, string stage, double durationMs, decimal costUsd);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline stage {Stage} failed ({ExceptionType})")]
    private static partial void LogStageFailed(ILogger logger, string stage, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline stage {Stage} goes on without source {Source}: {Reason}")]
    private static partial void LogSourceUnreadable(ILogger logger, string stage, string source, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline stage {Stage} failed: source {Source} failed")]
    private static partial void LogSourceFailed(ILogger logger, string stage, string source);

    [LoggerMessage(Level = LogLevel.Error, Message = "Digest {DigestId} was recorded but not delivered: delivery failed ({ExceptionType}) {Setting}")]
    private static partial void LogDeliveryFailed(ILogger logger, long digestId, string exceptionType, string setting);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline run did not deliver a digest: stage {Stage} failed ({ErrorType}) in {DurationMs} ms; total cost {TotalCostUsd} USD (cost complete: {CostComplete})")]
    private static partial void LogNotDelivered(ILogger logger, string stage, string errorType, double durationMs, decimal totalCostUsd, bool costComplete);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline run published digest {DigestId} on time (deadline {Deadline}) in {DurationMs} ms; total cost {TotalCostUsd} USD")]
    private static partial void LogPublishedOnTime(ILogger logger, long digestId, DateTimeOffset deadline, double durationMs, decimal totalCostUsd);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline run published digest {DigestId} late: deadline {Deadline}, published {FinishedAt}, in {DurationMs} ms; total cost {TotalCostUsd} USD")]
    private static partial void LogPublishedLate(ILogger logger, long digestId, DateTimeOffset deadline, DateTimeOffset finishedAt, double durationMs, decimal totalCostUsd);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline run delivered digest {DigestId} on time (deadline {Deadline}) in {DurationMs} ms; total cost {TotalCostUsd} USD")]
    private static partial void LogOnTime(ILogger logger, long digestId, DateTimeOffset deadline, double durationMs, decimal totalCostUsd);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline run delivered digest {DigestId} late: deadline {Deadline}, finished {FinishedAt}, in {DurationMs} ms; total cost {TotalCostUsd} USD")]
    private static partial void LogLate(ILogger logger, long digestId, DateTimeOffset deadline, DateTimeOffset finishedAt, double durationMs, decimal totalCostUsd);
}
