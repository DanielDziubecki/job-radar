using System.Data;
using System.Diagnostics;
using System.Text.Json;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Extraction;

/// <summary>
/// One extraction run over every raw offer that is due. Runs must not overlap: the due offers are read as a
/// snapshot without claiming them, so two concurrent runs would pay for the same offers and one would fail
/// on the unique offer rows. The caller that schedules it (the daily pipeline) runs it one at a time.
/// </summary>
public interface IExtractionJob
{
    /// <summary>Extracts every new or changed raw offer into a typed <see cref="Offer"/>; returns the run's counts and cost.</summary>
    Task<ExtractionRunSummary> RunAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="RunAsync(CancellationToken)"/>, but with <paramref name="archiveKey"/> set only the raw offers stored
    /// under that source key are judged and extracted (a run-now); the other due offers wait for the next full run. Null
    /// reads every due offer.
    /// </summary>
    Task<ExtractionRunSummary> RunAsync(string? archiveKey, CancellationToken cancellationToken) => RunAsync(cancellationToken);
}

/// <summary>
/// The outcome of one run. <see cref="Processed"/> = <see cref="Succeeded"/> + <see cref="Failed"/> + <see cref="CriteriaDropped"/>.
/// <see cref="CriteriaDropped"/> offers were dropped by their source's criteria before extraction and are not counted in
/// <see cref="Failed"/>; <see cref="CriteriaNotChecked"/> offers could not be judged this run and were extracted anyway.
/// <see cref="CriteriaJudgeCostUsd"/> is the criteria judge's part of <see cref="TotalCostUsd"/>.
/// <see cref="Deferred"/> offers hit an LLM request failure and are tried again next run; <see cref="Skipped"/>
/// offers were already extracted for their current content. <see cref="TotalCostUsd"/> sums every cost the model
/// reported (deferred offers included); <see cref="CallsWithoutReportedCost"/> counts responses without one.
/// <see cref="CostPerThousandOffersUsd"/> is the total cost per 1,000 processed offers, null when none was processed.
/// A run stopped early by a streak of failures with one code carries <see cref="StopFailureCode"/>, <see cref="NotAttempted"/>
/// and <see cref="StopSourceKeys"/>.
/// </summary>
public sealed record ExtractionRunSummary(
    int Processed,
    int Succeeded,
    int Failed,
    int Deferred,
    int Skipped,
    decimal TotalCostUsd,
    int CallsWithoutReportedCost,
    decimal? CostPerThousandOffersUsd,
    int CriteriaDropped = 0,
    int CriteriaNotChecked = 0,
    decimal CriteriaJudgeCostUsd = 0m)
{
    /// <summary>
    /// The failure code shared by the <see cref="ExtractionOptions.StopAfterConsecutiveFailures"/> Failed offers in a row
    /// that stopped the run early; null when the run was not stopped.
    /// </summary>
    public string? StopFailureCode { get; init; }

    /// <summary>The due offers the run never started because it stopped early; 0 when it was not stopped.</summary>
    public int NotAttempted { get; init; }

    /// <summary>The distinct archive keys (<c>raw_offers.source</c>) of the offers in the streak that stopped the run; empty when not stopped.</summary>
    public IReadOnlyList<string> StopSourceKeys { get; init; } = [];

    /// <summary>
    /// Due offers left without an outcome because the run reached <see cref="ExtractionOptions.MaxUsdPerRun"/>: they stay due
    /// for the next run. 0 when the spending limit did not stop the run.
    /// </summary>
    public int NotStarted { get; init; }

    /// <summary><see cref="ExtractionJob.RunCostLimitStopReason"/> when the spending limit stopped the run; otherwise null.</summary>
    public string? StopReason { get; init; }
}

/// <summary>
/// Sends each due raw offer (no <see cref="OfferExtraction"/> row, one for another content hash, or one Failed with
/// <c>answer_empty</c> or <see cref="AnswerTruncatedReason"/> for the current hash whose
/// <see cref="OfferExtraction.EmptyAnswerRetries"/> is below <see cref="ExtractionOptions.MaxEmptyAnswerRetries"/>) to the
/// <see cref="IChatClient"/> keyed <see cref="LlmSteps.Extraction"/> with the extraction prompt resolved once per run
/// through <see cref="IPromptProvider"/> (Langfuse, or the embedded extraction.md fallback) and a
/// JSON-schema response format. An answer that is not valid JSON or fails validation is retried up to
/// <see cref="ExtractionOptions.MaxAttempts"/> calls in total, then recorded as Failed. An empty or non-JSON answer whose
/// <c>ChatResponse.FinishReason</c> is <see cref="ChatFinishReason.Length"/> (cut off by the output limit, often after
/// spending it on reasoning) counts as <see cref="AnswerTruncatedReason"/> instead of the parser's <c>answer_empty</c> or
/// <c>answer_not_json</c>; the attempt-rejected and failed log lines carry the last finish reason code and the reasoning
/// tokens (<see cref="LlmUsage.ReasoningTokensKey"/>), both null when the response reported none. A valid answer is stored as
/// the raw offer's <see cref="Offer"/> with its salary ranges, together with a Succeeded outcome, in one transaction.
/// An <see cref="LlmInputTooLargeException"/> (the request is over the step's limit; nothing was sent) records the
/// offer as Failed with reason <c>input_too_large</c> after that one call, so it is skipped until its content changes.
/// An <see cref="LlmRequestFailedException"/> writes nothing for the offer, so the next run tries it again; an
/// <see cref="LlmNotConfiguredException"/> stops the run. Logs and spans carry ids and reason codes, never offer text.
/// Up to <see cref="ExtractionOptions.MaxParallel"/> offers are checked and extracted at the same time, each in its own DI
/// scope; offers with the same content hash run one after another. A failure of one offer touches only that offer; an
/// <see cref="LlmNotConfiguredException"/> or a cancellation starts no further offer and is rethrown once the offers in
/// flight have ended. After <see cref="ExtractionOptions.StopAfterConsecutiveFailures"/> offers in a row ended Failed with the
/// same failure code (criteria drops and deferred offers neither extend nor break the streak; a success or another code
/// does), no further offer starts: the rest get no write and stay due for the next run. An offer starts only while the
/// streak plus the offers in flight is below the threshold, so in parallel too no more offers are attempted than needed.
/// A judgment or an answer already received is saved even when the run was cancelled meanwhile
/// (a run-now timeout), and no new judge or extraction call starts once the run's token is cancelled.
/// Each run has a fresh <see cref="RunCostBudget"/> of <see cref="ExtractionOptions.MaxUsdPerRun"/> for its judge and
/// extraction calls together: each call first reserves its upper bound (<see cref="ExtractionCostBounds"/>), and once a
/// reservation is refused no further call starts. Calls in flight finish and are saved; offers left without an outcome get
/// no extraction row, stay due, are counted in <see cref="ExtractionRunSummary.NotStarted"/>, and their managed sources are
/// marked <see cref="OfferSource.RunCostLimitReason"/>.
/// </summary>
public sealed partial class ExtractionJob(
    IServiceScopeFactory scopes,
    IOptions<ExtractionOptions> options,
    IOptions<CriteriaOptions> criteriaOptions,
    IPromptProvider promptProvider,
    ExtractionCostBounds costBounds,
    TimeProvider timeProvider,
    ILogger<ExtractionJob> logger) : IExtractionJob
{
    /// <summary>The line before the raw payload in the user message.</summary>
    public const string PayloadStart = "<<<OFFER PAYLOAD START>>>";

    /// <summary>The line after the raw payload in the user message.</summary>
    public const string PayloadEnd = "<<<OFFER PAYLOAD END>>>";

    /// <summary>The name of the span of one offer's extraction.</summary>
    public const string SpanName = "extraction.offer";

    /// <summary>The span tag holding the failure reason code.</summary>
    public const string FailureReasonTag = "jobradar.extraction.failure_reason";

    /// <summary>The span tag holding the criteria check outcome of the offer.</summary>
    public const string CriteriaOutcomeTag = "jobradar.criteria.outcome";

    /// <summary>The span tag holding the criteria check's reason code.</summary>
    public const string CriteriaReasonTag = "jobradar.criteria.reason";

    /// <summary>The span tag set on a check copied from another source of the same saved filter.</summary>
    public const string CriteriaSharedTag = "jobradar.criteria.shared";

    /// <summary>The check reason code of an offer dropped by a high-probability 'fails'.</summary>
    public const string FailsHighProbabilityReason = "fails_high_probability";

    /// <summary>The failure code of an empty or non-JSON answer cut off by the output limit (finish reason <c>length</c>).</summary>
    public const string AnswerTruncatedReason = OfferExtraction.AnswerTruncatedReason;

    /// <summary>The check reason code of a source whose stored criteria can't be read.</summary>
    public const string CriteriaInvalidReason = "criteria_invalid";

    /// <summary>The summary's stop reason of a run stopped at its spending limit.</summary>
    public const string RunCostLimitStopReason = OfferSource.RunCostLimitReason;

    /// <summary>The extraction system prompt, embedded from <c>Extraction/Prompts/extraction.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <inheritdoc />
    public Task<ExtractionRunSummary> RunAsync(CancellationToken cancellationToken) => RunAsync(null, cancellationToken);

    /// <inheritdoc />
    public async Task<ExtractionRunSummary> RunAsync(string? archiveKey, CancellationToken cancellationToken)
    {
        var maxAttempts = options.Value.MaxAttempts;
        var tally = new Tally();
        var streak = new FailureStreak(options.Value.StopAfterConsecutiveFailures);
        var extractionBound = costBounds.ExtractionUsd();
        if (extractionBound is null)
        {
            // Without a declared price the run reserves 0 per call: it stops once the reported spend reaches the limit,
            // and calls in flight then can go over it.
            LogNoCallBound(logger, options.Value.MaxUsdPerRun);
        }

        var run = new RunBudget(new RunCostBudget(options.Value.MaxUsdPerRun), costBounds.CriteriaJudgeUsd() ?? 0m, extractionBound ?? 0m);
        List<DueOffer> due;
        Dictionary<string, SourceCriteriaRef> criteriaBySource;
        Dictionary<long, OfferCriteriaCheck> checks;
        int total;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();

            // Both queries read one snapshot, so offers ingested in between can't skew Skipped. The snapshot
            // ends before any model call.
            var snapshot = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using var snapshotScope = snapshot.ConfigureAwait(false);
            var scoped = archiveKey is null ? context.RawOffers : context.RawOffers.Where(r => r.Source == archiveKey);
            total = await scoped.CountAsync(cancellationToken).ConfigureAwait(false);
            var maxRetries = options.Value.MaxEmptyAnswerRetries;
            due = await (
                from raw in scoped
                join extraction in context.OfferExtractions on raw.Id equals extraction.RawOfferId into extractions
                from extraction in extractions.DefaultIfEmpty()
                where extraction == null
                    || extraction.ContentHash != raw.ContentHash
                    || (extraction.Status == ExtractionStatus.Failed
                        && (extraction.FailureReason == OfferExtraction.AnswerEmptyReason || extraction.FailureReason == OfferExtraction.AnswerTruncatedReason)
                        && extraction.EmptyAnswerRetries < maxRetries)
                orderby raw.Id
                select new DueOffer(raw.Id, raw.Source, raw.ExternalId, raw.Payload, raw.ContentHash))
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            // Only managed sources (src-… keys) carry criteria; an RSS row never does.
            var keys = due.Select(o => o.Source).Where(s => s.StartsWith(OfferSource.ArchiveKeyPrefix, StringComparison.Ordinal)).Distinct().ToList();
            criteriaBySource = keys.Count == 0
                ? []
                : await context.OfferSources.AsNoTracking()
                    .Where(s => keys.Contains(s.ArchiveKey) && s.Kind != OfferSource.RssKind && s.Criteria != null)
                    .ToDictionaryAsync(s => s.ArchiveKey, s => new SourceCriteriaRef(s.Criteria!, s.FilterId), StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
            var judgedIds = due.Where(o => criteriaBySource.ContainsKey(o.Source)).Select(o => o.Id).ToList();
            checks = judgedIds.Count == 0
                ? []
                : await context.OfferCriteriaChecks.AsNoTracking()
                    .Where(c => judgedIds.Contains(c.RawOfferId))
                    .ToDictionaryAsync(c => c.RawOfferId, cancellationToken).ConfigureAwait(false);
            await snapshot.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        tally.Skipped = total - due.Count;
        // One prompt resolution per run: every offer in this run is extracted with the same text and version.
        var prompt = await promptProvider.GetAsync(EmbeddedPrompts.Extraction, cancellationToken).ConfigureAwait(false);
        // Offers with one content hash share a lane and run one after another, so a judged check of that content can
        // still be copied to the next one (FindSharedCheckAsync). Each lane is one offer in flight at a time.
        var lanes = due.GroupBy(o => o.ContentHash, StringComparer.Ordinal).Select(g => g.ToList()).ToList();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Value.MaxParallel, CancellationToken = cancellationToken };
        // Each offer gets the run's token, not the loop's: on an LlmNotConfiguredException the offers already in flight
        // finish, no new one starts, and the exception is rethrown once they have ended.
        await Parallel.ForEachAsync(lanes, parallel, async (lane, loopToken) =>
        {
            foreach (var offer in lane)
            {
                // The loop's token is cancelled by the run's token and by another offer's throw: start no further offer.
                if (loopToken.IsCancellationRequested)
                {
                    return;
                }

                // Stopped by the spending limit: this offer gets no outcome and stays due for the next run.
                if (run.Budget.Stopped)
                {
                    tally.AddNotStarted(offer.Source);
                    continue;
                }

                // Stopped by a streak of one failure code: this offer and the rest of its lane stay due.
                if (!await streak.TryStartAsync(loopToken).ConfigureAwait(false))
                {
                    return;
                }

                var outcome = OfferOutcome.Neutral;
                try
                {
                    outcome = await ProcessOfferAsync(offer, criteriaBySource, checks, prompt, maxAttempts, tally, run, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    streak.End(offer.Source, outcome);
                }

                if (outcome.IsNotStarted)
                {
                    // The spending limit refused one of its calls: nothing was written, so it stays due.
                    tally.AddNotStarted(offer.Source);
                }
            }
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var stopReason = tally.NotStarted > 0 ? RunCostLimitStopReason : null;
        if (stopReason is not null)
        {
            await MarkStoppedSourcesAsync(tally.NotStartedSources, cancellationToken).ConfigureAwait(false);
        }

        var processed = tally.Succeeded + tally.Failed + tally.CriteriaDropped;
        decimal? perThousand = processed == 0 ? null : tally.TotalCost / processed * 1000m;
        var stop = streak.Stop;
        var summary = new ExtractionRunSummary(
            processed, tally.Succeeded, tally.Failed, tally.Deferred, tally.Skipped, tally.TotalCost, tally.CallsWithoutCost, perThousand,
            tally.CriteriaDropped, tally.CriteriaNotChecked, tally.CriteriaJudgeCost)
        {
            StopFailureCode = stop?.Code,
            NotAttempted = stop is null ? 0 : due.Count - streak.Started,
            StopSourceKeys = stop?.SourceKeys ?? [],
            NotStarted = tally.NotStarted,
            StopReason = stopReason,
        };
        LogRunSummary(logger, summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred, summary.Skipped,
            summary.TotalCostUsd, summary.CostPerThousandOffersUsd, summary.CallsWithoutReportedCost,
            summary.CriteriaDropped, summary.CriteriaNotChecked, summary.CriteriaJudgeCostUsd, summary.StopFailureCode, summary.NotAttempted,
            run.Budget.LimitUsd, summary.StopReason, summary.NotStarted);
        return summary;
    }

    /// <summary>Marks each managed source (src-… key) with an offer left unread by the spending limit; other keys are skipped.</summary>
    private async Task MarkStoppedSourcesAsync(IReadOnlyCollection<string> sources, CancellationToken cancellationToken)
    {
        var managed = sources.Where(s => s.StartsWith(OfferSource.ArchiveKeyPrefix, StringComparison.Ordinal)).ToList();
        if (managed.Count == 0)
        {
            return;
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = new OfferSourceStore(scope.ServiceProvider.GetRequiredService<OfferDbContext>());
            foreach (var key in managed)
            {
                await store.MarkRunCostLimitAsync(key, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Checks then extracts one offer in a DI scope of its own (its own judge and extraction client), under an
    /// <see cref="SpanName"/> span whose parent is the caller's current activity. <see cref="OfferOutcome.NotStarted"/> when
    /// the spending limit refused one of its calls and the offer got no outcome.
    /// </summary>
    private async Task<OfferOutcome> ProcessOfferAsync(
        DueOffer offer, Dictionary<string, SourceCriteriaRef> criteriaBySource, Dictionary<long, OfferCriteriaCheck> checks,
        PromptResolution prompt, int maxAttempts, Tally tally, RunBudget run, CancellationToken cancellationToken)
    {
        var offerScope = scopes.CreateAsyncScope();
        await using (offerScope.ConfigureAwait(false))
        {
            using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
            activity?.SetTag("jobradar.raw_offer.id", offer.Id);
            if (criteriaBySource.TryGetValue(offer.Source, out var sourceCriteria))
            {
                var check = await CheckCriteriaAsync(offerScope.ServiceProvider, offer, sourceCriteria, checks.GetValueOrDefault(offer.Id), tally, run, activity, cancellationToken).ConfigureAwait(false);
                if (check == CheckResult.NotStarted)
                {
                    return OfferOutcome.NotStarted;
                }

                if (check == CheckResult.Dropped)
                {
                    // A criteria drop neither extends nor breaks a failure streak.
                    return OfferOutcome.Neutral;
                }
            }

            var client = offerScope.ServiceProvider.GetRequiredKeyedService<IChatClient>(LlmSteps.Extraction);
            return await ExtractAsync(client, prompt, offer, maxAttempts, tally, run, activity, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Judges <paramref name="offer"/> against its source's non-salary criteria, or reuses the check stored for its
    /// current content hash. Saves the check, and for a drop also the Failed/<see cref="OfferExtraction.CriteriaFailedReason"/>
    /// outcome. Returns <see cref="CheckResult.Dropped"/> when the offer was dropped and must not be extracted, and
    /// <see cref="CheckResult.NotStarted"/> when the spending limit refused the judge call (nothing is written).
    /// </summary>
    private async Task<CheckResult> CheckCriteriaAsync(
        IServiceProvider provider, DueOffer offer, SourceCriteriaRef source, OfferCriteriaCheck? existing, Tally tally, RunBudget run, Activity? activity, CancellationToken cancellationToken)
    {
        if (existing is not null && existing.ContentHash == offer.ContentHash)
        {
            // Judged once per content hash: a deferred extraction reuses last run's check.
            activity?.SetTag(CriteriaOutcomeTag, existing.Outcome.ToString());
            activity?.SetTag(CriteriaReasonTag, existing.ReasonCode);
            return await DroppedIfAsync(existing.Outcome == CriteriaCheckOutcome.Dropped, offer, tally, activity).ConfigureAwait(false);
        }

        SourceCriteria criteria;
        try
        {
            criteria = SourceCriteria.FromJson(source.Criteria);
        }
        catch (FormatException)
        {
            await SaveCheckAsync(offer, CriteriaCheckOutcome.NotChecked, null, CriteriaInvalidReason, null).ConfigureAwait(false);
            NotChecked(offer, CriteriaInvalidReason, tally, activity);
            return CheckResult.Extract;
        }

        if (!criteria.Criteria.Any(c => c.Kind != SourceCriterionKind.SalaryFloor))
        {
            // A salary floor is compared in code after extraction; nothing to judge.
            return CheckResult.Extract;
        }

        if (source.FilterId is { } filterId
            && await FindSharedCheckAsync(offer, filterId, criteria, cancellationToken).ConfigureAwait(false) is { } shared)
        {
            // Judged once per content hash for one saved filter: another source's check of the same content, made under
            // the same criteria without board fields, is copied at no cost.
            await SaveCheckAsync(offer, shared.Outcome, shared.Verdicts, shared.ReasonCode, 0m).ConfigureAwait(false);
            activity?.SetTag(CriteriaOutcomeTag, shared.Outcome.ToString());
            activity?.SetTag(CriteriaReasonTag, shared.ReasonCode);
            activity?.SetTag(CriteriaSharedTag, true);
            return await DroppedIfAsync(shared.Outcome == CriteriaCheckOutcome.Dropped, offer, tally, activity).ConfigureAwait(false);
        }

        // A cancelled run starts no new model call, whatever the judge does with the token.
        cancellationToken.ThrowIfCancellationRequested();
        if (await run.Budget.TryReserveAsync(run.JudgeBoundUsd, cancellationToken).ConfigureAwait(false) is not { } reservation)
        {
            return CheckResult.NotStarted;
        }

        CriteriaJudgment judgment;
        try
        {
            judgment = await provider.GetRequiredService<ICriteriaJudge>().JudgeAsync(offer.Payload, criteria, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmRequestFailedException)
        {
            judgment = new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable);
        }
        catch (LlmNotConfiguredException)
        {
            judgment = new CriteriaJudgment([], 0m, CriteriaJudgeFailure.NotConfigured);
        }
        catch (Exception)
        {
            run.Budget.Release(reservation);
            throw;
        }

        // A failed judgment reports no cost: its reservation is released (settled at 0).
        run.Budget.Settle(reservation, judgment.Failure is null ? judgment.Cost : 0m);

        if (judgment.Failure is { } failure)
        {
            var reason = FailureCode(failure);
            await SaveCheckAsync(offer, CriteriaCheckOutcome.NotChecked, null, reason, null).ConfigureAwait(false);
            NotChecked(offer, reason, tally, activity);
            return CheckResult.Extract;
        }

        tally.AddJudgeCost(judgment.Cost);
        var verdicts = VerdictsJson(judgment.Verdicts);
        if (CriteriaDropRule.IsDrop(judgment.Verdicts, criteriaOptions.Value.DropProbability))
        {
            await SaveCheckAsync(offer, CriteriaCheckOutcome.Dropped, verdicts, FailsHighProbabilityReason, judgment.Cost).ConfigureAwait(false);
            activity?.SetTag(CriteriaOutcomeTag, nameof(CriteriaCheckOutcome.Dropped));
            activity?.SetTag(CriteriaReasonTag, FailsHighProbabilityReason);
            return await DroppedIfAsync(true, offer, tally, activity).ConfigureAwait(false);
        }

        await SaveCheckAsync(offer, CriteriaCheckOutcome.Checked, verdicts, null, judgment.Cost).ConfigureAwait(false);
        activity?.SetTag(CriteriaOutcomeTag, nameof(CriteriaCheckOutcome.Checked));
        return CheckResult.Extract;
    }

    private async Task<CheckResult> DroppedIfAsync(bool dropped, DueOffer offer, Tally tally, Activity? activity) =>
        dropped && await DropAsync(offer, tally, activity).ConfigureAwait(false) ? CheckResult.Dropped : CheckResult.Extract;

    /// <summary>
    /// A judged (Checked or Dropped) check of another raw offer with <paramref name="offer"/>'s content hash, stored under the
    /// current archive key of a managed source with <paramref name="filterId"/> whose current criteria without board fields
    /// equal <paramref name="criteria"/>'s; null when there is none. Old keys of edited sources never match.
    /// </summary>
    private async Task<OfferCriteriaCheck?> FindSharedCheckAsync(DueOffer offer, long filterId, SourceCriteria criteria, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            var siblings = await context.OfferSources.AsNoTracking()
                .Where(s => s.FilterId == filterId && s.Kind != OfferSource.RssKind && s.Criteria != null)
                .Select(s => new { s.ArchiveKey, s.Criteria })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var stripped = criteria.WithoutBoardFields().ToJson();
            var keys = siblings.Where(s => SameCriteria(s.Criteria!, stripped)).Select(s => s.ArchiveKey).ToList();
            if (keys.Count == 0)
            {
                return null;
            }

            return await (
                from check in context.OfferCriteriaChecks.AsNoTracking()
                join raw in context.RawOffers on check.RawOfferId equals raw.Id
                where raw.Id != offer.Id
                    && keys.Contains(raw.Source)
                    && raw.ContentHash == offer.ContentHash
                    && check.ContentHash == offer.ContentHash
                    && (check.Outcome == CriteriaCheckOutcome.Checked || check.Outcome == CriteriaCheckOutcome.Dropped)
                orderby check.CheckedAt
                select check)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool SameCriteria(string criteriaJson, string strippedJson)
    {
        try
        {
            return OfferSource.SameJson(SourceCriteria.FromJson(criteriaJson).WithoutBoardFields().ToJson(), strippedJson);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void NotChecked(DueOffer offer, string reason, Tally tally, Activity? activity)
    {
        tally.AddCriteriaNotChecked();
        activity?.SetTag(CriteriaOutcomeTag, nameof(CriteriaCheckOutcome.NotChecked));
        activity?.SetTag(CriteriaReasonTag, reason);
        LogCriteriaNotChecked(logger, offer.Id, offer.Source, reason);
    }

    private async Task<bool> DropAsync(DueOffer offer, Tally tally, Activity? activity)
    {
        var extractedAt = timeProvider.GetUtcNow().ToUniversalTime();
        await SaveFailedAsync(offer, 0, OfferExtraction.CriteriaFailedReason, null, extractedAt).ConfigureAwait(false);
        tally.AddCriteriaDropped();
        activity?.SetTag("jobradar.extraction.attempts", 0);
        activity?.SetTag("jobradar.extraction.status", nameof(ExtractionStatus.Failed));
        activity?.SetTag(FailureReasonTag, OfferExtraction.CriteriaFailedReason);
        LogCriteriaDropped(logger, offer.Id, offer.Source, FailsHighProbabilityReason);
        return true;
    }

    private async Task SaveCheckAsync(DueOffer offer, CriteriaCheckOutcome outcome, string? verdicts, string? reason, decimal? cost)
    {
        // Not on the run's token: a check made (and maybe paid for) is saved even when a run-now timeout or a cancel fired
        // meanwhile, so the next run doesn't judge it again.
        var cancellationToken = CancellationToken.None;
        var checkedAt = timeProvider.GetUtcNow().ToUniversalTime();
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            var row = await context.OfferCriteriaChecks.SingleOrDefaultAsync(c => c.RawOfferId == offer.Id, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                context.OfferCriteriaChecks.Add(new OfferCriteriaCheck(offer.Id, offer.ContentHash, outcome, verdicts, reason, cost, checkedAt));
            }
            else
            {
                row.Record(offer.ContentHash, outcome, verdicts, reason, cost, checkedAt);
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The stored verdicts: criterion id, answer (lower case, or "refused") and the answer's probability; no text.</summary>
    internal static string VerdictsJson(IReadOnlyList<CriterionVerdict> verdicts)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var verdict in verdicts)
            {
                writer.WriteStartObject();
                writer.WriteString("criterion", verdict.CriterionId);
                if (verdict.Status == CriterionVerdictStatus.Answered && verdict.Answer is { } answer && verdict.Probabilities is { } p)
                {
                    writer.WriteString("verdict", answer.ToString().ToLowerInvariant());
                    writer.WriteNumber("probability", answer switch
                    {
                        CriterionAnswer.Meets => p.Meets,
                        CriterionAnswer.Fails => p.Fails,
                        _ => p.Unclear,
                    });
                }
                else
                {
                    writer.WriteString("verdict", "refused");
                    writer.WriteNull("probability");
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string FailureCode(CriteriaJudgeFailure failure) => failure switch
    {
        CriteriaJudgeFailure.NotConfigured => "not_configured",
        CriteriaJudgeFailure.Unreachable => "unreachable",
        CriteriaJudgeFailure.ErrorStatus => "error_status",
        CriteriaJudgeFailure.UnknownAnswerShape => "unknown_answer_shape",
        CriteriaJudgeFailure.InputTooLarge => "input_too_large",
        _ => "judge_failed",
    };

    /// <summary>
    /// Extracts one offer, each attempt under its own reservation. <see cref="OfferOutcome.NotStarted"/> when the spending
    /// limit refused an attempt: then nothing is written for the offer (it stays due), and the cost its earlier attempts
    /// reported stays counted.
    /// </summary>
    private async Task<OfferOutcome> ExtractAsync(
        IChatClient client, PromptResolution prompt, DueOffer offer, int maxAttempts, Tally tally, RunBudget run, Activity? activity, CancellationToken cancellationToken)
    {
        prompt.SetTags(activity);
        decimal? offerCost = null;
        var attempts = 0;
        string? failureReason = null;
        string? finishReason = null;
        long? reasoningTokens = null;
        ExtractedOffer? extracted = null;
        var messages = Messages(offer.Payload, prompt.Text);
        var chatOptions = new ChatOptions { ResponseFormat = ExtractedOfferParser.ResponseFormat };
        while (attempts < maxAttempts)
        {
            // A cancelled run starts no new model call, whatever the client does with the token. An earlier rejected
            // attempt of this offer is not saved then: the offer is extracted again in full at the next run.
            cancellationToken.ThrowIfCancellationRequested();
            if (await run.Budget.TryReserveAsync(run.ExtractionBoundUsd, cancellationToken).ConfigureAwait(false) is not { } reservation)
            {
                // The spending limit: nothing is written, so the offer stays due for the next run.
                activity?.SetTag("jobradar.extraction.attempts", attempts);
                activity?.SetTag("jobradar.extraction.status", "NotStarted");
                return OfferOutcome.NotStarted;
            }

            attempts++;
            ChatResponse response;
            try
            {
                response = await client.GetResponseAsync(messages, chatOptions, cancellationToken).ConfigureAwait(false);
                run.Budget.Settle(reservation, ReportedCost(response) ?? 0m);
            }
            catch (LlmRequestFailedException exception)
            {
                // A failed call reports no cost: its reservation is released.
                run.Budget.Release(reservation);
                tally.AddDeferred();
                activity?.SetTag("jobradar.extraction.attempts", attempts);
                activity?.SetTag("jobradar.extraction.status", "Deferred");
                activity?.SetStatus(ActivityStatusCode.Error, nameof(LlmRequestFailedException));
                LogDeferred(logger, offer.Id, offer.Source, offer.ExternalId, attempts, exception.Status);
                return OfferOutcome.Neutral;
            }
            catch (LlmInputTooLargeException)
            {
                run.Budget.Release(reservation);
                // Nothing was sent and the same content would be refused again: fail now, without retrying.
                failureReason = LlmInputTooLargeException.ReasonCode;
                break;
            }
            catch (LlmNotConfiguredException)
            {
                run.Budget.Release(reservation);
                activity?.SetStatus(ActivityStatusCode.Error, nameof(LlmNotConfiguredException));
                throw;
            }
            catch (Exception)
            {
                run.Budget.Release(reservation);
                throw;
            }

            if (ReportedCost(response) is { } cost)
            {
                offerCost = (offerCost ?? 0m) + cost;
                tally.AddCost(cost);
            }
            else
            {
                tally.AddCallWithoutCost();
            }

            finishReason = response.FinishReason?.Value;
            reasoningTokens = ReportedReasoningTokens(response);
            var result = ExtractedOfferParser.Parse(response.Text, offer.Payload);
            if (result.Offer is { } valid)
            {
                extracted = valid;
                break;
            }

            failureReason = result.FailureReason ?? "invalid";
            if (response.FinishReason == ChatFinishReason.Length && failureReason is OfferExtraction.AnswerEmptyReason or "answer_not_json")
            {
                failureReason = AnswerTruncatedReason;
            }

            LogAttemptRejected(logger, offer.Id, attempts, maxAttempts, failureReason, finishReason, reasoningTokens);
        }

        activity?.SetTag("jobradar.extraction.attempts", attempts);
        var extractedAt = timeProvider.GetUtcNow().ToUniversalTime();
        if (extracted is not null)
        {
            await SaveSucceededAsync(offer, extracted, attempts, offerCost, extractedAt).ConfigureAwait(false);
            tally.AddSucceeded();
            activity?.SetTag("jobradar.extraction.status", nameof(ExtractionStatus.Succeeded));
            return OfferOutcome.Succeeded;
        }

        var reason = failureReason ?? "invalid";
        await SaveFailedAsync(offer, attempts, reason, offerCost, extractedAt).ConfigureAwait(false);
        tally.AddFailed();
        activity?.SetTag("jobradar.extraction.status", nameof(ExtractionStatus.Failed));
        activity?.SetTag(FailureReasonTag, reason);
        activity?.SetStatus(ActivityStatusCode.Error, reason);
        LogFailed(logger, offer.Id, offer.Source, offer.ExternalId, attempts, reason, finishReason, reasoningTokens);
        return OfferOutcome.Failed(reason);
    }

    private static long? ReportedReasoningTokens(ChatResponse response) =>
        response.AdditionalProperties is not null && response.AdditionalProperties.TryGetValue(LlmUsage.ReasoningTokensKey, out var value)
            ? value switch
            {
                long l => l,
                int i => i,
                _ => null,
            }
            : null;

    private async Task SaveSucceededAsync(DueOffer offer, ExtractedOffer extracted, int attempts, decimal? cost, DateTimeOffset extractedAt)
    {
        // Not on the run's token: an answer already received (and paid for) is saved even after a timeout or a cancel.
        var cancellationToken = CancellationToken.None;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var existing = await context.Offers.Include(o => o.SalaryRanges)
                    .SingleOrDefaultAsync(o => o.RawOfferId == offer.Id, cancellationToken).ConfigureAwait(false);
                if (existing is null)
                {
                    context.Offers.Add(extracted.ToOffer(offer.Id));
                }
                else
                {
                    // Delete and flush the old ranges first: the new ones reuse positions under the unique (offer_id, position) index.
                    context.SalaryRanges.RemoveRange(existing.SalaryRanges);
                    existing.SalaryRanges.Clear();
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    existing.ReplaceExtractedFields(
                        extracted.Title, extracted.Url, extracted.Company, extracted.Seniority, extracted.ContractTypes, extracted.CreateRanges(),
                        extracted.WorkMode, extracted.Locations, extracted.RequiredSkills, extracted.NiceToHaveSkills, extracted.PostedDate);
                }

                await RecordOutcomeAsync(context, offer, ExtractionStatus.Succeeded, attempts, null, cost, extractedAt, cancellationToken).ConfigureAwait(false);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveFailedAsync(DueOffer offer, int attempts, string reason, decimal? cost, DateTimeOffset extractedAt)
    {
        // Not on the run's token, like SaveSucceededAsync: the outcome of work already done is kept after a cancel.
        var cancellationToken = CancellationToken.None;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            await RecordOutcomeAsync(context, offer, ExtractionStatus.Failed, attempts, reason, cost, extractedAt, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RecordOutcomeAsync(
        OfferDbContext context, DueOffer offer, ExtractionStatus status, int attempts, string? reason, decimal? cost, DateTimeOffset extractedAt, CancellationToken cancellationToken)
    {
        var row = await context.OfferExtractions.SingleOrDefaultAsync(e => e.RawOfferId == offer.Id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            context.OfferExtractions.Add(new OfferExtraction(offer.Id, offer.ContentHash, status, attempts, reason, cost, extractedAt));
        }
        else
        {
            row.Record(offer.ContentHash, status, attempts, reason, cost, extractedAt);
        }
    }

    /// <summary>
    /// The exact extraction call shape: <paramref name="systemPrompt"/> as the system message and the raw payload
    /// wrapped in <see cref="PayloadStart"/>/<see cref="PayloadEnd"/> as the user message. Public so the eval runner
    /// sends the same request the job does.
    /// </summary>
    public static List<ChatMessage> Messages(string payload, string systemPrompt) =>
    [
        new(ChatRole.System, systemPrompt),
        new(ChatRole.User, $"{PayloadStart}\n{payload}\n{PayloadEnd}"),
    ];

    /// <summary>The USD cost a response reported under <see cref="LlmUsage.CostKey"/>, or null; shared with the board test read.</summary>
    internal static decimal? ReportedCost(ChatResponse response)
    {
        if (response.AdditionalProperties is null || !response.AdditionalProperties.TryGetValue(LlmUsage.CostKey, out var value))
        {
            return null;
        }

        return value switch
        {
            double d when double.IsFinite(d) && Math.Abs(d) < 1e15 => (decimal)d,
            decimal m => m,
            _ => null,
        };
    }

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Extraction.Prompts.extraction.md";
        using var stream = typeof(ExtractionJob).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>How one offer ended for the failure streak: a success, a failure with its code, or neither (a drop, a deferral).</summary>
    private sealed record OfferOutcome(bool IsSuccess, string? FailureCode, bool IsNotStarted = false)
    {
        public static readonly OfferOutcome Neutral = new(false, null);

        public static readonly OfferOutcome Succeeded = new(true, null);

        /// <summary>The spending limit refused one of its calls: no outcome, neutral for the streak, and the offer stays due.</summary>
        public static readonly OfferOutcome NotStarted = new(false, null, true);

        public static OfferOutcome Failed(string code) => new(false, code);
    }

    /// <summary>The outcome of an offer's criteria check for the rest of its processing.</summary>
    private enum CheckResult
    {
        Extract,
        Dropped,
        NotStarted,
    }

    /// <summary>The run's budget and the per-call upper bounds reserved before each judge and extraction call.</summary>
    private sealed record RunBudget(RunCostBudget Budget, decimal JudgeBoundUsd, decimal ExtractionBoundUsd);

    /// <summary>The code and the distinct source keys of the streak that stopped a run.</summary>
    private sealed record StreakStop(string Code, IReadOnlyList<string> SourceKeys);

    /// <summary>
    /// The run's current streak of Failed offers with one code, and the gate that starts an offer only while the streak
    /// plus the offers in flight stays below the threshold. Offers in flight together update it, so every change takes the lock.
    /// </summary>
    private sealed class FailureStreak(int threshold)
    {
        private readonly Lock _gate = new();
        private readonly List<string> _sources = [];
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _code;
        private int _length;
        private int _inFlight;
        private int _started;

        public StreakStop? Stop { get; private set; }

        public int Started
        {
            get
            {
                lock (_gate)
                {
                    return _started;
                }
            }
        }

        /// <summary>Waits until an offer may start; false once the run is stopped.</summary>
        public async Task<bool> TryStartAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (Stop is not null)
                    {
                        return false;
                    }

                    if (_length + _inFlight < threshold)
                    {
                        _inFlight++;
                        _started++;
                        return true;
                    }

                    wait = _changed.Task;
                }

                try
                {
                    await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The loop was cancelled (the run's token, or another offer's throw): start nothing more.
                    return false;
                }
            }
        }

        /// <summary>Ends a started offer with <paramref name="outcome"/>.</summary>
        public void End(string source, OfferOutcome outcome)
        {
            TaskCompletionSource changed;
            lock (_gate)
            {
                _inFlight--;
                if (outcome.IsSuccess)
                {
                    _code = null;
                    _length = 0;
                    _sources.Clear();
                }
                else if (outcome.FailureCode is { } code)
                {
                    if (!string.Equals(code, _code, StringComparison.Ordinal))
                    {
                        _code = code;
                        _length = 0;
                        _sources.Clear();
                    }

                    _length++;
                    if (!_sources.Contains(source, StringComparer.Ordinal))
                    {
                        _sources.Add(source);
                    }

                    if (_length >= threshold && Stop is null)
                    {
                        Stop = new StreakStop(code, [.. _sources]);
                    }
                }

                changed = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            changed.TrySetResult();
        }
    }

    private sealed record DueOffer(long Id, string Source, string ExternalId, string Payload, string ContentHash);

    /// <summary>A managed source's criteria JSON and its saved filter, read in the run's snapshot.</summary>
    private sealed record SourceCriteriaRef(string Criteria, long? FilterId);

    /// <summary>The run's counts and costs; offers in flight together update it, so every change takes the lock.</summary>
    private sealed class Tally
    {
        private readonly Lock _gate = new();
        private int _succeeded;
        private int _failed;
        private int _deferred;
        private int _callsWithoutCost;
        private int _criteriaDropped;
        private int _criteriaNotChecked;
        private decimal _totalCost;
        private decimal _criteriaJudgeCost;
        private int _notStarted;
        private readonly HashSet<string> _notStartedSources = new(StringComparer.Ordinal);

        public int Skipped { get; set; }

        public int NotStarted => Read(ref _notStarted);

        public IReadOnlyCollection<string> NotStartedSources
        {
            get
            {
                lock (_gate)
                {
                    return [.. _notStartedSources];
                }
            }
        }

        public void AddNotStarted(string source)
        {
            lock (_gate)
            {
                _notStarted++;
                _notStartedSources.Add(source);
            }
        }

        public int Succeeded => Read(ref _succeeded);

        public int Failed => Read(ref _failed);

        public int Deferred => Read(ref _deferred);

        public int CallsWithoutCost => Read(ref _callsWithoutCost);

        public int CriteriaDropped => Read(ref _criteriaDropped);

        public int CriteriaNotChecked => Read(ref _criteriaNotChecked);

        public decimal TotalCost
        {
            get
            {
                lock (_gate)
                {
                    return _totalCost;
                }
            }
        }

        public decimal CriteriaJudgeCost
        {
            get
            {
                lock (_gate)
                {
                    return _criteriaJudgeCost;
                }
            }
        }

        public void AddSucceeded() => Increment(ref _succeeded);

        public void AddFailed() => Increment(ref _failed);

        public void AddDeferred() => Increment(ref _deferred);

        public void AddCallWithoutCost() => Increment(ref _callsWithoutCost);

        public void AddCriteriaDropped() => Increment(ref _criteriaDropped);

        public void AddCriteriaNotChecked() => Increment(ref _criteriaNotChecked);

        public void AddCost(decimal cost)
        {
            lock (_gate)
            {
                _totalCost += cost;
            }
        }

        public void AddJudgeCost(decimal cost)
        {
            lock (_gate)
            {
                _totalCost += cost;
                _criteriaJudgeCost += cost;
            }
        }

        private int Read(ref int field)
        {
            lock (_gate)
            {
                return field;
            }
        }

        private void Increment(ref int field)
        {
            lock (_gate)
            {
                field++;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Extraction run limit of {MaxUsdPerRun} USD has no per-call bound: the extraction model has no valid price entry, so calls are refused only once the reported spend reaches the limit")]
    private static partial void LogNoCallBound(ILogger logger, decimal maxUsdPerRun);

    [LoggerMessage(Level = LogLevel.Information, Message = "Raw offer {RawOfferId} ({Source}) dropped by its source's criteria before extraction: {ReasonCode}")]
    private static partial void LogCriteriaDropped(ILogger logger, long rawOfferId, string source, string reasonCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Raw offer {RawOfferId} ({Source}) not checked against its source's criteria: {ReasonCode}; extracting it anyway")]
    private static partial void LogCriteriaNotChecked(ILogger logger, long rawOfferId, string source, string reasonCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Extraction of raw offer {RawOfferId}: attempt {Attempt} of {MaxAttempts} rejected ({FailureReason}; finish reason {FinishReason}, {ReasoningTokens} reasoning tokens)")]
    private static partial void LogAttemptRejected(ILogger logger, long rawOfferId, int attempt, int maxAttempts, string failureReason, string? finishReason, long? reasoningTokens);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Extraction of raw offer {RawOfferId} ({Source}/{ExternalId}) failed after {Attempts} attempts: {FailureReason} (finish reason {FinishReason}, {ReasoningTokens} reasoning tokens)")]
    private static partial void LogFailed(ILogger logger, long rawOfferId, string source, string externalId, int attempts, string failureReason, string? finishReason, long? reasoningTokens);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Extraction of raw offer {RawOfferId} ({Source}/{ExternalId}) deferred: the LLM request failed on attempt {Attempt} (HTTP status {Status})")]
    private static partial void LogDeferred(ILogger logger, long rawOfferId, string source, string externalId, int attempt, int? status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Extraction run: {Processed} processed ({Succeeded} succeeded, {Failed} failed), {Deferred} deferred, {Skipped} skipped; total cost {TotalCostUsd} USD, {CostPerThousandOffersUsd} USD per 1,000 offers, {CallsWithoutReportedCost} calls without reported cost; criteria: {CriteriaDropped} dropped, {CriteriaNotChecked} not checked, judge cost {CriteriaJudgeCostUsd} USD; stopped early on {StopFailureCode} with {NotAttempted} offers not attempted; limit {MaxUsdPerRun} USD per run, stop reason {StopReason}, {NotStarted} offers not started")]
    private static partial void LogRunSummary(
        ILogger logger, int processed, int succeeded, int failed, int deferred, int skipped, decimal totalCostUsd, decimal? costPerThousandOffersUsd, int callsWithoutReportedCost,
        int criteriaDropped, int criteriaNotChecked, decimal criteriaJudgeCostUsd, string? stopFailureCode, int notAttempted,
        decimal maxUsdPerRun, string? stopReason, int notStarted);
}
