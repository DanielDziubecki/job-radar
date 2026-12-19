using System.Diagnostics;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ingestion;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Ranking;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Pipeline;

/// <summary>
/// The daily pipeline: ingestion, extraction, deduplication, ranking (hard filter and scoring), digest composition
/// and delivery, in that order. Runs must not overlap; the worker's scheduler runs it one at a time.
/// </summary>
public interface IDailyPipeline
{
    /// <summary>
    /// Runs every stage in order and stops at the first that fails; a failure is reported in the summary, not
    /// thrown. <paramref name="deadline"/> is the instant the digest should be delivered by.
    /// </summary>
    Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken);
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

    /// <summary>The private-data guard was closed, so this private stage (ranking, digest, delivery) did not run.</summary>
    Skipped,
}

/// <summary>One stage's outcome: its status, how long it took, the LLM cost it reported (0 when none) and, when it failed, why.</summary>
public sealed record PipelineStageOutcome(PipelineStage Stage, PipelineStageStatus Status, TimeSpan Duration, decimal CostUsd, string? ErrorType);

/// <summary>
/// The outcome of one run: every stage (in order), the run's total cost (extraction + deduplication + ranking), the
/// composed digest's id and the delivered path when it got that far, whether it was delivered, and whether it was
/// delivered by the deadline (false when it was not delivered). When a cost-bearing stage threw before reporting its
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

    /// <summary>The outcome of <paramref name="stage"/>.</summary>
    public PipelineStageOutcome this[PipelineStage stage] => Stages.Single(s => s.Stage == stage);
}

/// <summary>
/// Runs the stages inside one <c>pipeline.run</c> span, each in a child span <c>pipeline.&lt;stage&gt;</c> tagged with
/// <see cref="StageTag"/>, <see cref="CostTag"/> (0 for stages that call no model) and, when it failed, its error
/// type. A stage fails when its job throws; ingestion also fails when any source failed. A failed stage is logged
/// at Error and the later stages do not run, so nothing is delivered. The clock is read as soon as the sender
/// returns, and that instant is compared with the deadline, so logging and span export after delivery never make a
/// run late. A cost-bearing stage that throws leaves the run's cost marked incomplete. After deduplication the
/// <see cref="PrivateDataGuard"/> is evaluated: while it is closed, ranking, digest and delivery are
/// <see cref="PipelineStageStatus.Skipped"/>, nothing private is read or written, and the run is not a failure (the run
/// span carries <see cref="PrivateDataTag"/> with the reason code and an Unset status). Logs and spans carry stage
/// names, counts, costs, ids, reason codes and exception types, never offer or profile text.
/// </summary>
public sealed partial class DailyPipeline(
    PrivateDataGuard guard,
    IIngestionJob ingestion,
    IExtractionJob extraction,
    IDeduplicationJob deduplication,
    IRankingJob ranking,
    IDigestComposer composer,
    IDigestSender sender,
    TimeProvider timeProvider,
    ILogger<DailyPipeline> logger) : IDailyPipeline
{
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

    /// <summary>The error type of an ingestion stage that failed because a source failed.</summary>
    public const string SourceFailedErrorType = "SourceFailed";

    /// <summary>The span name of <paramref name="stage"/>.</summary>
    public static string SpanName(PipelineStage stage) => "pipeline." + StageName(stage);

    /// <summary>The lowercase name of <paramref name="stage"/>, as tagged and logged.</summary>
    public static string StageName(PipelineStage stage) => stage.ToString().ToLowerInvariant();

    /// <inheritdoc />
    public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        using var run = JobRadarActivitySources.ActivitySource.StartActivity(RunSpanName);
        var outcomes = new List<PipelineStageOutcome>();
        long? digestId = null;
        string? path = null;
        ComposedDigest? digest = null;
        DateTimeOffset? deliveredAt = null;

        var ok = await StageAsync(PipelineStage.Ingestion, outcomes, async () =>
        {
            var summary = await ingestion.RunAsync(cancellationToken).ConfigureAwait(false);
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
                StageResult.Ok((await extraction.RunAsync(cancellationToken).ConfigureAwait(false)).TotalCostUsd), cancellationToken).ConfigureAwait(false)
            && await StageAsync(PipelineStage.Deduplication, outcomes, async () =>
                StageResult.Ok((await deduplication.RunAsync(cancellationToken).ConfigureAwait(false)).TotalCostUsd), cancellationToken).ConfigureAwait(false);

        // The guard is evaluated for every run, after the stages that hold no private data and before any that do.
        PrivateDataLockReason? locked = null;
        if (ok)
        {
            var decision = guard.Evaluate();
            if (!decision.IsOpen)
            {
                locked = decision.Reason;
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
            LogPrivateStagesSkipped(logger, reasonCode);
        }
        else
        {
            ok = ok
            && await StageAsync(PipelineStage.Ranking, outcomes, async () =>
                StageResult.Ok((await ranking.RunAsync(cancellationToken).ConfigureAwait(false)).TotalCostUsd), cancellationToken).ConfigureAwait(false)
            && await StageAsync(PipelineStage.Digest, outcomes, async () =>
            {
                digest = await composer.ComposeAsync(cancellationToken).ConfigureAwait(false);
                digestId = digest.DigestId;
                return StageResult.Ok(0m);
            }, cancellationToken).ConfigureAwait(false)
            && await StageAsync(PipelineStage.Delivery, outcomes, async () =>
            {
                var composed = digest ?? throw new InvalidOperationException("No digest was composed.");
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
        }

        foreach (var stage in Enum.GetValues<PipelineStage>().Skip(outcomes.Count))
        {
            outcomes.Add(new PipelineStageOutcome(stage, PipelineStageStatus.NotRun, TimeSpan.Zero, 0m, null));
        }

        var total = outcomes.Where(o => IsCostBearing(o.Stage)).Sum(o => o.CostUsd);
        var costComplete = !outcomes.Any(o => o.Status == PipelineStageStatus.Failed && IsCostBearing(o.Stage));
        run?.SetTag(CostTag, (double)total);
        run?.SetTag(CostCompleteTag, costComplete);
        var onTime = false;
        // A locked run is neither delivered nor on time, and not a failure: the private stages were skipped on purpose.
        if (locked is null && ok)
        {
            var finishedAt = deliveredAt ?? timeProvider.GetUtcNow();
            onTime = finishedAt <= deadline;
            if (onTime)
            {
                LogOnTime(logger, digestId ?? 0, deadline, total);
            }
            else
            {
                LogLate(logger, digestId ?? 0, deadline, finishedAt, total);
            }
        }
        else if (locked is null)
        {
            var failed = outcomes.First(o => o.Status == PipelineStageStatus.Failed);
            run?.SetStatus(ActivityStatusCode.Error, StageName(failed.Stage));
            LogNotDelivered(logger, StageName(failed.Stage), failed.ErrorType ?? string.Empty, total, costComplete);
        }

        run?.SetTag(OnTimeTag, onTime);
        return new PipelineRunSummary(outcomes, total, digestId, path, ok && locked is null, onTime, deadline) { CostComplete = costComplete };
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

    private static bool IsCostBearing(PipelineStage stage) =>
        stage is PipelineStage.Extraction or PipelineStage.Deduplication or PipelineStage.Ranking;

    private static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    private sealed record StageResult(decimal CostUsd, string? ErrorType)
    {
        public static StageResult Ok(decimal cost) => new(cost, null);

        public static StageResult Fail(string errorType) => new(0m, errorType);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline run skipped ranking, digest and delivery: private data is locked ({PrivateDataReason})")]
    private static partial void LogPrivateStagesSkipped(ILogger logger, string privateDataReason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline stage {Stage} succeeded in {DurationMs} ms; cost {CostUsd} USD")]
    private static partial void LogStageSucceeded(ILogger logger, string stage, double durationMs, decimal costUsd);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline stage {Stage} failed ({ExceptionType})")]
    private static partial void LogStageFailed(ILogger logger, string stage, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline stage {Stage} failed: source {Source} failed")]
    private static partial void LogSourceFailed(ILogger logger, string stage, string source);

    [LoggerMessage(Level = LogLevel.Error, Message = "Digest {DigestId} was recorded but not delivered: delivery failed ({ExceptionType}) {Setting}")]
    private static partial void LogDeliveryFailed(ILogger logger, long digestId, string exceptionType, string setting);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline run did not deliver a digest: stage {Stage} failed ({ErrorType}); total cost {TotalCostUsd} USD (cost complete: {CostComplete})")]
    private static partial void LogNotDelivered(ILogger logger, string stage, string errorType, decimal totalCostUsd, bool costComplete);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline run delivered digest {DigestId} on time (deadline {Deadline}); total cost {TotalCostUsd} USD")]
    private static partial void LogOnTime(ILogger logger, long digestId, DateTimeOffset deadline, decimal totalCostUsd);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline run delivered digest {DigestId} late: deadline {Deadline}, finished {FinishedAt}; total cost {TotalCostUsd} USD")]
    private static partial void LogLate(ILogger logger, long digestId, DateTimeOffset deadline, DateTimeOffset finishedAt, decimal totalCostUsd);
}
