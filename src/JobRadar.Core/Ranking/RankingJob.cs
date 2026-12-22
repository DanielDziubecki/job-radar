using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector;

namespace JobRadar.Core.Ranking;

/// <summary>
/// One ranking run over every canonical offer that is due for the current profile version. Runs must not overlap:
/// the due offers are read as a snapshot without claiming them. The caller that schedules it (the daily pipeline)
/// runs it one at a time.
/// </summary>
public interface IRankingJob
{
    /// <summary>
    /// Scores every due canonical offer that passes the hard filter against <paramref name="profile"/>, the run's one
    /// snapshot; returns the run's counts and cost.
    /// </summary>
    Task<RankingRunSummary> RunAsync(ProfileSnapshot profile, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="RunAsync(ProfileSnapshot, CancellationToken)"/>, but with <paramref name="archiveKey"/> set only
    /// canonical offers whose own raw offer is stored under that source key are candidates (a run-now); the other due
    /// offers wait for the next full run. Null ranks every due offer.
    /// </summary>
    Task<RankingRunSummary> RunAsync(ProfileSnapshot profile, string? archiveKey, CancellationToken cancellationToken) =>
        RunAsync(profile, cancellationToken);
}

/// <summary>
/// The outcome of one run. <see cref="Processed"/> = <see cref="Scored"/> + <see cref="Failed"/> + <see cref="ScreenedOut"/>.
/// <see cref="Deferred"/> offers hit an LLM request failure and are tried again next run. <see cref="Rejected"/>
/// offers failed a deal-breaker and were not sent. <see cref="ScreenedOut"/> offers the cheap screening model
/// rejected as obvious misfits (the cascade, <see cref="RankingCascadeOptions.Enabled"/>); they have a Rejected row
/// and never reached the strong model. <see cref="Ineligible"/> canonical offers of a group never shown
/// have no Succeeded extraction for their raw offer's current content. Offers whose dedup group was already shown in a
/// published digest are not candidates (<see cref="PreScoreCandidates"/>) and are in no count. <see cref="Skipped"/> offers already have a row for their
/// current content and this profile version. <see cref="TotalCostUsd"/> sums every cost the models reported
/// (deferred offers and screening included); <see cref="ScreeningCostUsd"/> is the screening share of it;
/// <see cref="CallsWithoutReportedCost"/> counts responses without one.
/// <see cref="CostPerThousandOffersUsd"/> is the total cost per 1,000 processed offers, null when none was processed.
/// <see cref="Prefiltered"/> counts the Cut rows the vector prefilter wrote this run; they are not part of
/// <see cref="Processed"/>.
/// </summary>
public sealed record RankingRunSummary(
    int Processed,
    int Scored,
    int Failed,
    int Deferred,
    int Rejected,
    int Ineligible,
    int Skipped,
    decimal TotalCostUsd,
    int CallsWithoutReportedCost,
    int ScreenedOut,
    decimal ScreeningCostUsd,
    decimal? CostPerThousandOffersUsd)
{
    /// <summary>
    /// The ids of the <see cref="Rejected"/> offers (those <see cref="HardFilter"/> rejected in this run), ascending;
    /// skipped and ineligible offers are not listed.
    /// </summary>
    public IReadOnlyList<long> RejectedOfferIds { get; init; } = [];

    /// <summary>The ids of the <see cref="ScreenedOut"/> offers, ascending; empty while the cascade is off.</summary>
    public IReadOnlyList<long> ScreenedOutOfferIds { get; init; } = [];

    /// <summary>The Cut rows the vector prefilter wrote this run (<c>Ranking:PrefilterTopN</c>); 0 while it is off or skipped.</summary>
    public int Prefiltered { get; init; }
}

/// <summary>
/// Takes each pre-score candidate (<see cref="PreScoreCandidates.Of"/>: canonical, dedup group never in a published
/// digest, raw offer extracted successfully for its current content, no date cutoff), applies <see cref="HardFilter"/>,
/// and, while <see cref="RankingOptions.PrefilterTopN"/> is above 0 and more offers are due than it keeps, runs the
/// vector prefilter: it embeds the due offers without a current embedding, embeds the profile once per version
/// (profile-data marker, guard checked), keeps the N due offers nearest the profile by pgvector cosine distance in
/// PostgreSQL and stores every other due offer as a done Cut row. An oversized profile or a failed embedding call
/// skips the prefilter (reason logged, every due offer ranked). Then, while the cascade is on
/// (<see cref="RankingCascadeOptions.Enabled"/>), it screens each passing offer with
/// <see cref="OfferScreen"/>: a reject is stored as a Rejected row and never sent to the strong model, every other
/// outcome falls through. The offers that reach strong ranking go to the
/// <see cref="IChatClient"/> keyed <see cref="LlmSteps.Ranking"/> with the ranking prompt resolved once per run
/// through <see cref="IPromptProvider"/> (Langfuse, or the embedded ranking.md fallback), a JSON-schema
/// response format and the profile-data marker. A valid answer is stored in <c>offer_scores</c> for the offer and
/// the snapshot's profile version (<see cref="ProfileSnapshot.Version"/>); an answer that stays invalid after
/// <see cref="RankingOptions.MaxAttempts"/> calls is stored as Failed, and so is a request over the step's limit
/// (<see cref="LlmInputTooLargeException"/>, reason <c>input_too_large</c>) after one call, so it is skipped while
/// its content and the profile version are unchanged. An <see cref="LlmRequestFailedException"/>
/// writes nothing, so the next run tries again; <see cref="LlmNotConfiguredException"/> stops the run. While the
/// private-data guard is closed the run throws <see cref="PrivateDataLockedException"/> before any database access. Logs and spans carry ids, counts and reason codes, never
/// profile, offer or answer text.
/// </summary>
public sealed partial class RankingJob(
    PrivateDataGuard guard,
    IServiceScopeFactory scopes,
    IOptions<RankingOptions> options,
    OfferScreen offerScreen,
    IPromptProvider promptProvider,
    TimeProvider timeProvider,
    ILogger<RankingJob> logger) : IRankingJob
{
    /// <summary>The line before the CV summary in the user message.</summary>
    public const string CvSummaryStart = "<<<PROFILE CV SUMMARY START>>>";

    /// <summary>The line after the CV summary in the user message.</summary>
    public const string CvSummaryEnd = "<<<PROFILE CV SUMMARY END>>>";

    /// <summary>The line before the must-haves in the user message.</summary>
    public const string MustHavesStart = "<<<PROFILE MUST-HAVES START>>>";

    /// <summary>The line after the must-haves in the user message.</summary>
    public const string MustHavesEnd = "<<<PROFILE MUST-HAVES END>>>";

    /// <summary>The line before the preferences in the user message.</summary>
    public const string PreferencesStart = "<<<PROFILE PREFERENCES START>>>";

    /// <summary>The line after the preferences in the user message.</summary>
    public const string PreferencesEnd = "<<<PROFILE PREFERENCES END>>>";

    /// <summary>The line before the offer's typed fields (JSON) in the user message.</summary>
    public const string OfferFieldsStart = "<<<OFFER FIELDS START>>>";

    /// <summary>The line after the offer's typed fields in the user message.</summary>
    public const string OfferFieldsEnd = "<<<OFFER FIELDS END>>>";

    /// <summary>The line before the raw payload in the user message.</summary>
    public const string PayloadStart = "<<<OFFER PAYLOAD START>>>";

    /// <summary>The line after the raw payload in the user message.</summary>
    public const string PayloadEnd = "<<<OFFER PAYLOAD END>>>";

    /// <summary>The line before the language the reason is written in, the last part of a ranking request.</summary>
    public const string ReasonLanguageStart = "<<<REASON LANGUAGE START>>>";

    /// <summary>The line after the reason language in a ranking request.</summary>
    public const string ReasonLanguageEnd = "<<<REASON LANGUAGE END>>>";

    /// <summary>The name of the span of one offer's scoring.</summary>
    public const string SpanName = "ranking.offer";

    /// <summary>The span tag holding the offer id.</summary>
    public const string OfferIdTag = "jobradar.offer.id";

    /// <summary>The span tag holding the profile version (<see cref="ProfileSnapshot.Version"/>).</summary>
    public const string ProfileVersionTag = "jobradar.ranking.profile_version";

    /// <summary>The span tag holding the outcome: Succeeded, Failed or Deferred.</summary>
    public const string StatusTag = "jobradar.ranking.status";

    /// <summary>The span tag holding the number of model calls.</summary>
    public const string AttemptsTag = "jobradar.ranking.attempts";

    /// <summary>The span tag holding the stored score.</summary>
    public const string ScoreTag = "jobradar.ranking.score";

    /// <summary>The span tag holding the failure reason code.</summary>
    public const string FailureReasonTag = "jobradar.ranking.failure_reason";

    /// <summary>The ranking system prompt, embedded from <c>Ranking/Prompts/ranking.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    private static readonly JsonSerializerOptions FieldsJson = new() { WriteIndented = true };

    /// <inheritdoc />
    public Task<RankingRunSummary> RunAsync(ProfileSnapshot profile, CancellationToken cancellationToken) =>
        RunAsync(profile, null, cancellationToken);

    /// <inheritdoc />
    public async Task<RankingRunSummary> RunAsync(ProfileSnapshot profile, string? archiveKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        guard.EnsureOpen();
        var profileVersion = profile.Version;
        var maxAttempts = options.Value.MaxAttempts;
        var tally = new Tally();
        var due = new List<DueOffer>();
        AppLanguage reasonLanguage;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);

            // Read once per run, like the prompt; not part of any score or version key, so a switch never rescores.
            reasonLanguage = await new AppSettingsStore(context).GetLanguageAsync(cancellationToken).ConfigureAwait(false) ?? AppLanguage.Pl;

            // Every query reads one snapshot; it ends before any model call.
            var snapshot = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using var snapshotScope = snapshot.ConfigureAwait(false);
            // Offers in a group already shown in a published digest are not candidates and fall outside every counter.
            var neverShown = archiveKey is null
                ? PreScoreCandidates.NeverShown(context)
                : PreScoreCandidates.NeverShown(context).Where(o => context.RawOffers.Any(r => r.Id == o.RawOfferId && r.Source == archiveKey));
            var canonical = await neverShown
                .AsNoTracking()
                .Include(o => o.SalaryRanges)
                .OrderBy(o => o.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var candidates = (await PreScoreCandidates.Of(context).Select(o => o.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
            var ids = canonical.Select(o => o.Id).ToList();
            var states = await (
                from offer in context.Offers
                where ids.Contains(offer.Id)
                join raw in context.RawOffers on offer.RawOfferId equals raw.Id
                join score in context.OfferScores.Where(s => s.ProfileVersion == profileVersion) on offer.Id equals score.OfferId into scores
                from score in scores.DefaultIfEmpty()
                select new OfferState(
                    offer.Id,
                    raw.Payload,
                    raw.ContentHash,
                    score == null ? null : score.ContentHash))
                .ToDictionaryAsync(s => s.OfferId, cancellationToken).ConfigureAwait(false);
            var criteria = await SourceCriteriaInputs.ForOffersAsync(context, ids, cancellationToken).ConfigureAwait(false);
            await snapshot.CommitAsync(cancellationToken).ConfigureAwait(false);

            foreach (var offer in canonical)
            {
                var state = states[offer.Id];
                if (!candidates.Contains(offer.Id))
                {
                    // Canonical and never shown, but not extracted successfully for its current content.
                    tally.Ineligible++;
                }
                else if (state.ScoreHash == state.ContentHash)
                {
                    tally.Skipped++;
                }
                else if (!HardFilter.Evaluate(offer, profile.Profile.DealBreakers).Passed
                    || (criteria.TryGetValue(offer.Id, out var input)
                        && SourceCriteriaDecision.EvaluateStored(offer.SalaryRanges, input.Criteria, input.Outcome, input.Verdicts).RejectedByFloor))
                {
                    // The profile's hard filter, or the salary floor of the offer's own source: not sent, no row.
                    tally.Rejected++;
                    tally.RejectedOfferIds.Add(offer.Id);
                }
                else
                {
                    due.Add(new DueOffer(offer, state.Payload, state.ContentHash));
                }
            }
        }

        var prefilterTopN = options.Value.PrefilterTopN;
        if (prefilterTopN > 0 && due.Count > prefilterTopN)
        {
            due = await PrefilterAsync(due, profile, profileVersion, prefilterTopN, tally, cancellationToken).ConfigureAwait(false);
        }

        if (due.Count > 0)
        {
            // One prompt resolution per run: every offer in this run is screened and scored with the same texts.
            var prompt = await promptProvider.GetAsync(EmbeddedPrompts.Ranking, cancellationToken).ConfigureAwait(false);
            var screeningPrompt = options.Value.Cascade.Enabled
                ? await promptProvider.GetAsync(EmbeddedPrompts.Screening, cancellationToken).ConfigureAwait(false)
                : null;
            var clientScope = scopes.CreateAsyncScope();
            await using (clientScope.ConfigureAwait(false))
            {
                var client = clientScope.ServiceProvider.GetRequiredKeyedService<IChatClient>(LlmSteps.Ranking);
                // The screening client is resolved only while the cascade is on.
                var screeningClient = options.Value.Cascade.Enabled
                    ? clientScope.ServiceProvider.GetRequiredKeyedService<IChatClient>(LlmSteps.Screening)
                    : null;
                foreach (var offer in due)
                {
                    if (screeningClient is not null
                        && screeningPrompt is not null
                        && await ScreenAsync(screeningClient, screeningPrompt, profile, profileVersion, offer, tally, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    await ScoreAsync(client, prompt, profile, profileVersion, offer, reasonLanguage, maxAttempts, tally, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var processed = tally.Scored + tally.Failed + tally.ScreenedOut;
        decimal? perThousand = processed == 0 ? null : tally.TotalCost / processed * 1000m;
        var summary = new RankingRunSummary(
            processed, tally.Scored, tally.Failed, tally.Deferred, tally.Rejected, tally.Ineligible, tally.Skipped,
            tally.TotalCost, tally.CallsWithoutCost, tally.ScreenedOut, tally.ScreeningCost, perThousand)
        {
            RejectedOfferIds = tally.RejectedOfferIds.Order().ToList().AsReadOnly(),
            ScreenedOutOfferIds = tally.ScreenedOutOfferIds.Order().ToList().AsReadOnly(),
            Prefiltered = tally.Prefiltered,
        };
        LogRunSummary(logger, summary.Processed, summary.Scored, summary.Failed, summary.ScreenedOut, summary.Prefiltered, summary.Deferred, summary.Rejected, summary.Ineligible,
            summary.Skipped, summary.TotalCostUsd, summary.ScreeningCostUsd, summary.CostPerThousandOffersUsd, summary.CallsWithoutReportedCost);
        return summary;
    }

    /// <summary>
    /// The vector prefilter. Embeds the due offers without a current <c>offer_embeddings</c> row (public board text,
    /// no profile-data marker, batched like deduplication), then reads the profile embedding cache under the guard;
    /// on a miss it embeds the profile text once (profile-data marker, guard checked before the call and before the
    /// write) and stores it for the version and pinned model. Keeps the <paramref name="topN"/> due offers nearest the
    /// profile by pgvector cosine distance in PostgreSQL (ties by ascending offer id; offers with no comparable
    /// current vector rank after all comparable ones, by id) and stores every other due offer as a done Cut row.
    /// Fail-soft, never retried: an oversized profile or an embedding call that throws
    /// <see cref="LlmInputTooLargeException"/> or <see cref="LlmRequestFailedException"/> skips the prefilter and ranks
    /// every due offer; <see cref="LlmNotConfiguredException"/> and <see cref="PrivateDataLockedException"/> propagate.
    /// </summary>
    private async Task<List<DueOffer>> PrefilterAsync(
        List<DueOffer> due, ProfileSnapshot profile, string profileVersion, int topN, Tally tally, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            // Resolved only while the prefilter runs.
            var embeddings = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var llm = scope.ServiceProvider.GetRequiredService<LlmOptions>();
            var model = llm.EmbeddingModel ?? throw new LlmNotConfiguredException(LlmOptions.EmbeddingModelSetting, "is blank");
            var limits = llm.EmbeddingLimits();
            try
            {
                var comparableIds = await EmbedOffersAsync(context, embeddings, due, model, limits, tally, cancellationToken).ConfigureAwait(false);

                // The profile cache is private: nothing reads or writes it once the guard has closed.
                guard.EnsureOpenFor(context);
                var profileVector = await ProfileVectorAsync(context, embeddings, profile, profileVersion, model, limits, tally, cancellationToken).ConfigureAwait(false);
                if (profileVector is null)
                {
                    return due;
                }

                var dueIds = due.Select(o => o.Offer.Id).ToList();
                // Only offers with a current, comparable vector compete for the slots; an oversized offer keeps its
                // stale vector out of the query. All due ids stay for the ascending-id fallback.
                var keptIds = (await context.NearestOfferIdsAsync(model, profileVector, topN, comparableIds, cancellationToken).ConfigureAwait(false)).ToList();
                if (keptIds.Count < topN)
                {
                    keptIds.AddRange(dueIds.Except(keptIds).Order().Take(topN - keptIds.Count));
                }

                var kept = keptIds.ToHashSet();
                var scoredAt = timeProvider.GetUtcNow().ToUniversalTime();
                foreach (var offer in due.Where(o => !kept.Contains(o.Offer.Id)))
                {
                    await SaveAsync(offer.Offer.Id, profileVersion, offer.ContentHash, ScoreStatus.Cut, null, 0, null, null, scoredAt, cancellationToken).ConfigureAwait(false);
                    tally.Prefiltered++;
                }

                return due.Where(o => kept.Contains(o.Offer.Id)).ToList();
            }
            catch (LlmInputTooLargeException)
            {
                LogPrefilterSkipped(logger, "embedding_input_too_large");
                return due;
            }
            catch (LlmRequestFailedException)
            {
                LogPrefilterSkipped(logger, "embedding_request_failed");
                return due;
            }
        }
    }

    /// <summary>
    /// Embeds the due offers whose <c>offer_embeddings</c> row is not current for the pinned model and the canonical
    /// text's hash, in batches of at most <c>Llm:Limits:Embeddings:MaxBatchSize</c>, committing each batch. Offer text
    /// is public board data, so no call carries the profile-data marker. An offer whose text is over the embedding
    /// input limit is never sent (nothing is truncated) and keeps no comparable vector. Returns the ids of the offers
    /// with a current, comparable vector after embedding (every offer within the limit): only these compete for the
    /// kept slots, so a stale vector on an oversized offer cannot displace a comparable one.
    /// </summary>
    private async Task<List<long>> EmbedOffersAsync(
        OfferDbContext context, IEmbeddingGenerator<string, Embedding<float>> embeddings, List<DueOffer> due, string model, LlmEmbeddingLimits limits, Tally tally, CancellationToken cancellationToken)
    {
        var rows = due.Select(o =>
        {
            var text = DeduplicationJob.CanonicalText(o.Offer.Title, o.Offer.Company, o.Offer.RequiredSkills, o.Payload);
            return (Offer: o, Text: text, TextHash: Hash(text), TooLarge: Encoding.UTF8.GetByteCount(text) > limits.MaxInputTokens);
        }).ToList();
        var ids = rows.Select(r => r.Offer.Offer.Id).ToList();
        var stored = await context.OfferEmbeddings.AsNoTracking()
            .Where(e => ids.Contains(e.OfferId))
            .ToDictionaryAsync(e => e.OfferId, cancellationToken).ConfigureAwait(false);
        var toEmbed = rows
            .Where(r => !r.TooLarge && !(stored.TryGetValue(r.Offer.Offer.Id, out var row) && row.Model == model && row.TextHash == r.TextHash))
            .ToList();
        foreach (var batch in toEmbed.Chunk(limits.MaxBatchSize))
        {
            var vectors = await embeddings.GenerateAsync(batch.Select(r => r.Text), null, cancellationToken).ConfigureAwait(false);
            if (vectors.Count != batch.Length)
            {
                throw new InvalidOperationException($"The embedding generator returned {vectors.Count} vectors for {batch.Length} inputs.");
            }

            AccountEmbeddingCost(vectors, tally);
            var batchIds = batch.Select(r => r.Offer.Offer.Id).ToList();
            var existing = await context.OfferEmbeddings.Where(e => batchIds.Contains(e.OfferId)).ToDictionaryAsync(e => e.OfferId, cancellationToken).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow().ToUniversalTime();
            for (var i = 0; i < batch.Length; i++)
            {
                var offerId = batch[i].Offer.Offer.Id;
                var vector = vectors[i].Vector.ToArray();
                if (existing.TryGetValue(offerId, out var row))
                {
                    row.Replace(model, batch[i].TextHash, vector, now);
                }
                else
                {
                    context.OfferEmbeddings.Add(new OfferEmbedding(offerId, model, batch[i].TextHash, vector, now));
                }
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            context.ChangeTracker.Clear();
        }

        return rows.Where(r => !r.TooLarge).Select(r => r.Offer.Offer.Id).ToList();
    }

    /// <summary>
    /// The profile's stored vector for this version, model and text hash, or a fresh one: the profile text is embedded
    /// once with the profile-data marker (guard checked right before the call) and stored under the guard. Returns
    /// null when the profile text is over the embedding input limit: nothing is sent or truncated and the prefilter
    /// is skipped. The limit is checked before the cache, so a vector stored under a higher limit is not reused once
    /// the limit is lowered.
    /// </summary>
    private async Task<Vector?> ProfileVectorAsync(
        OfferDbContext context, IEmbeddingGenerator<string, Embedding<float>> embeddings, ProfileSnapshot profile, string profileVersion, string model, LlmEmbeddingLimits limits, Tally tally, CancellationToken cancellationToken)
    {
        var text = ProfileEmbeddingText(profile);
        // Checked before the cache: a vector cached under a higher limit must not slip past a lowered one and let
        // the run cut offers.
        if (Encoding.UTF8.GetByteCount(text) > limits.MaxInputTokens)
        {
            LogPrefilterSkipped(logger, "profile_too_large");
            return null;
        }

        var textHash = Hash(text);
        var row = await context.ProfileEmbeddings
            .SingleOrDefaultAsync(p => p.ProfileVersion == profileVersion && p.Model == model, cancellationToken).ConfigureAwait(false);
        if (row is not null && row.TextHash == textHash)
        {
            return row.Embedding;
        }

        guard.EnsureOpen();
        var result = await embeddings.GenerateAsync([text], new EmbeddingGenerationOptions().WithProfileData(), cancellationToken).ConfigureAwait(false);
        if (result.Count != 1)
        {
            throw new InvalidOperationException($"The embedding generator returned {result.Count} vectors for 1 profile input.");
        }

        AccountEmbeddingCost(result, tally);
        var vector = new Vector(result[0].Vector.ToArray());
        guard.EnsureOpenFor(context);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        if (row is null)
        {
            context.ProfileEmbeddings.Add(new ProfileEmbedding(profileVersion, model, textHash, vector, now));
        }
        else
        {
            row.Replace(model, textHash, vector, now);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return vector;
    }

    /// <summary>
    /// The profile text the prefilter embeds: the CV summary and the preferences between their delimiter lines. Shared
    /// with the ranking eval, which embeds the same text.
    /// </summary>
    public static string ProfileEmbeddingText(ProfileSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new StringBuilder()
            .Append(CvSummaryStart).Append('\n').Append(snapshot.Profile.CvSummary).Append('\n').Append(CvSummaryEnd).Append('\n')
            .Append(PreferencesStart).Append('\n').Append(snapshot.PreferencesText).Append(PreferencesEnd)
            .ToString();
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void AccountEmbeddingCost(GeneratedEmbeddings<Embedding<float>> result, Tally tally)
    {
        if (EmbeddingReportedCost(result) is { } cost)
        {
            tally.TotalCost += cost;
        }
        else
        {
            tally.CallsWithoutCost++;
        }
    }

    private static decimal? EmbeddingReportedCost(GeneratedEmbeddings<Embedding<float>> result)
    {
        if (result.AdditionalProperties is null || !result.AdditionalProperties.TryGetValue(LlmUsage.CostKey, out var value))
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

    /// <summary>Screens one offer; true when it was rejected and stored, so it never reaches the strong model.</summary>
    private async Task<bool> ScreenAsync(
        IChatClient screeningClient, PromptResolution screeningPrompt, ProfileSnapshot profile, string profileVersion, DueOffer offer, Tally tally, CancellationToken cancellationToken)
    {
        var result = await offerScreen.ScreenAsync(
            screeningClient, Messages(profile, offer, screeningPrompt.Text), screeningPrompt, offer.Offer.Id, profileVersion, cancellationToken).ConfigureAwait(false);
        if (result.ResponseReceived)
        {
            if (result.CostUsd is { } cost)
            {
                tally.TotalCost += cost;
                tally.ScreeningCost += cost;
            }
            else
            {
                tally.CallsWithoutCost++;
            }
        }

        if (result.Fit != ScreeningFit.Reject)
        {
            return false;
        }

        var scoredAt = timeProvider.GetUtcNow().ToUniversalTime();
        await SaveAsync(offer.Offer.Id, profileVersion, offer.ContentHash, ScoreStatus.Rejected, null, 1, null, result.CostUsd, scoredAt, cancellationToken)
            .ConfigureAwait(false);
        tally.ScreenedOut++;
        tally.ScreenedOutOfferIds.Add(offer.Offer.Id);
        return true;
    }

    private async Task ScoreAsync(
        IChatClient client, PromptResolution prompt, ProfileSnapshot profile, string profileVersion, DueOffer offer, AppLanguage reasonLanguage, int maxAttempts, Tally tally, CancellationToken cancellationToken)
    {
        var offerId = offer.Offer.Id;
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        activity?.SetTag(OfferIdTag, offerId);
        activity?.SetTag(ProfileVersionTag, profileVersion);
        prompt.SetTags(activity);
        decimal? offerCost = null;
        var attempts = 0;
        string? failureReason = null;
        RankingAnswer? answer = null;
        var messages = Messages(profile, offer, prompt.Text, reasonLanguage);
        while (attempts < maxAttempts)
        {
            attempts++;
            var chatOptions = new ChatOptions { ResponseFormat = RankingAnswerParser.ResponseFormat }.WithProfileData();
            ChatResponse response;
            try
            {
                // Every request carries the profile: none is sent, not even a retry, once the guard has closed.
                guard.EnsureOpen();
                response = await client.GetResponseAsync(messages, chatOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmRequestFailedException exception)
            {
                tally.Deferred++;
                activity?.SetTag(AttemptsTag, attempts);
                activity?.SetTag(StatusTag, "Deferred");
                activity?.SetStatus(ActivityStatusCode.Error, nameof(LlmRequestFailedException));
                LogDeferred(logger, offerId, attempts, exception.Status);
                return;
            }
            catch (LlmInputTooLargeException)
            {
                // Nothing was sent and the same content would be refused again: fail now, without retrying.
                failureReason = LlmInputTooLargeException.ReasonCode;
                break;
            }
            catch (LlmNotConfiguredException)
            {
                activity?.SetStatus(ActivityStatusCode.Error, nameof(LlmNotConfiguredException));
                throw;
            }
            catch (PrivateDataLockedException)
            {
                activity?.SetStatus(ActivityStatusCode.Error, nameof(PrivateDataLockedException));
                throw;
            }

            if (ReportedCost(response) is { } cost)
            {
                offerCost = (offerCost ?? 0m) + cost;
                tally.TotalCost += cost;
            }
            else
            {
                tally.CallsWithoutCost++;
            }

            var result = RankingAnswerParser.Parse(response.Text);
            if (result.Answer is { } valid)
            {
                answer = valid;
                break;
            }

            failureReason = result.FailureReason ?? "invalid";
            LogAttemptRejected(logger, offerId, attempts, maxAttempts, failureReason);
        }

        activity?.SetTag(AttemptsTag, attempts);
        var scoredAt = timeProvider.GetUtcNow().ToUniversalTime();
        if (answer is not null)
        {
            await SaveAsync(offerId, profileVersion, offer.ContentHash, ScoreStatus.Succeeded, answer, attempts, null, offerCost, scoredAt, cancellationToken)
                .ConfigureAwait(false);
            tally.Scored++;
            activity?.SetTag(StatusTag, nameof(ScoreStatus.Succeeded));
            activity?.SetTag(ScoreTag, answer.Score);
            return;
        }

        var reason = failureReason ?? "invalid";
        await SaveAsync(offerId, profileVersion, offer.ContentHash, ScoreStatus.Failed, null, attempts, reason, offerCost, scoredAt, cancellationToken)
            .ConfigureAwait(false);
        tally.Failed++;
        activity?.SetTag(StatusTag, nameof(ScoreStatus.Failed));
        activity?.SetTag(FailureReasonTag, reason);
        activity?.SetStatus(ActivityStatusCode.Error, reason);
        LogFailed(logger, offerId, attempts, reason);
    }

    private async Task SaveAsync(
        long offerId,
        string profileVersion,
        string contentHash,
        ScoreStatus status,
        RankingAnswer? answer,
        int attempts,
        string? failureReason,
        decimal? cost,
        DateTimeOffset scoredAt,
        CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();

            // The context reads the connection string again; the guard checks the target this write actually uses.
            guard.EnsureOpenFor(context);
            var row = await context.OfferScores
                .SingleOrDefaultAsync(s => s.OfferId == offerId && s.ProfileVersion == profileVersion, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                context.OfferScores.Add(new OfferScore(
                    offerId, profileVersion, contentHash, status, answer?.Score, answer?.Reason, answer?.Gaps, attempts, failureReason, cost, scoredAt));
            }
            else
            {
                row.Record(contentHash, status, answer?.Score, answer?.Reason, answer?.Gaps, attempts, failureReason, cost, scoredAt);
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The system message is exactly <paramref name="systemPrompt"/> (ranking or screening); the user message holds the
    /// profile (without deal-breakers) and the offer, each part between fixed delimiter lines, and is shared by both
    /// steps. A database snapshot has empty must-haves and its saved text
    /// as the preferences; its CV summary is the capped CV in CV-backed mode and empty on fallback. A ranking request
    /// passes <paramref name="reasonLanguage"/>; a screening request passes none.
    /// </summary>
    private static List<ChatMessage> Messages(ProfileSnapshot snapshot, DueOffer offer, string systemPrompt, AppLanguage? reasonLanguage = null) =>
        Messages(snapshot, offer.Offer, offer.Payload, systemPrompt, reasonLanguage);

    /// <summary>
    /// The screening or ranking request for <paramref name="offer"/> and its raw <paramref name="payload"/>: the system
    /// message is exactly <paramref name="systemPrompt"/>, the user message the shared profile and offer text. Public
    /// so the ranking eval builds byte-identical requests from an in-memory offer. With <paramref name="reasonLanguage"/>
    /// (ranking requests) the user message ends with a sixth part: the language's English name between
    /// <see cref="ReasonLanguageStart"/> and <see cref="ReasonLanguageEnd"/>; without it (screening) it ends at the payload.
    /// </summary>
    public static List<ChatMessage> Messages(ProfileSnapshot snapshot, Offer offer, string payload, string systemPrompt, AppLanguage? reasonLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(offer);
        var profile = snapshot.Profile;
        var user = new StringBuilder()
            .Append(CvSummaryStart).Append('\n').Append(profile.CvSummary).Append('\n').Append(CvSummaryEnd).Append('\n')
            .Append(MustHavesStart).Append('\n').Append(Bullets(profile.MustHaves)).Append(MustHavesEnd).Append('\n')
            .Append(PreferencesStart).Append('\n').Append(snapshot.PreferencesText).Append(PreferencesEnd).Append('\n')
            .Append(OfferFieldsStart).Append('\n').Append(OfferFields(offer)).Append('\n').Append(OfferFieldsEnd).Append('\n')
            .Append(PayloadStart).Append('\n').Append(payload).Append('\n').Append(PayloadEnd);
        if (reasonLanguage is { } language)
        {
            user.Append('\n').Append(ReasonLanguageStart).Append('\n').Append(LanguageName(language)).Append('\n').Append(ReasonLanguageEnd);
        }

        return
        [
            new(ChatRole.System, systemPrompt),
            new(ChatRole.User, user.ToString()),
        ];
    }

    /// <summary>The English name the ranking prompt reads for <paramref name="language"/>.</summary>
    public static string LanguageName(AppLanguage language) => language == AppLanguage.En ? "English" : "Polish";

    private static string Bullets(IEnumerable<string> items) =>
        string.Concat(items.Select(item => $"- {item}\n"));

    private static string OfferFields(Offer offer) => JsonSerializer.Serialize(
        new
        {
            title = offer.Title,
            company = offer.Company,
            seniority = offer.Seniority,
            contractTypes = offer.ContractTypes,
            salaryRanges = offer.SalaryRanges.OrderBy(r => r.Position).Select(r => new
            {
                contractType = r.ContractType,
                min = r.Min,
                max = r.Max,
                currency = r.Currency,
                period = r.Period.ToString().ToLowerInvariant(),
            }),
            workMode = offer.WorkMode,
            locations = offer.Locations,
            requiredSkills = offer.RequiredSkills,
            niceToHaveSkills = offer.NiceToHaveSkills,
            postedDate = offer.PostedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            url = offer.Url,
        },
        FieldsJson);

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
        const string name = "JobRadar.Core.Ranking.Prompts.ranking.md";
        using var stream = typeof(RankingJob).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record OfferState(long OfferId, string Payload, string ContentHash, string? ScoreHash);

    private sealed record DueOffer(Offer Offer, string Payload, string ContentHash);

    private sealed class Tally
    {
        public int Scored { get; set; }

        public int Failed { get; set; }

        public int Deferred { get; set; }

        public int Rejected { get; set; }

        public List<long> RejectedOfferIds { get; } = [];

        public int Ineligible { get; set; }

        public int Skipped { get; set; }

        public int ScreenedOut { get; set; }

        public int Prefiltered { get; set; }

        public List<long> ScreenedOutOfferIds { get; } = [];

        public decimal TotalCost { get; set; }

        public decimal ScreeningCost { get; set; }

        public int CallsWithoutCost { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ranking of offer {OfferId}: attempt {Attempt} of {MaxAttempts} rejected ({FailureReason})")]
    private static partial void LogAttemptRejected(ILogger logger, long offerId, int attempt, int maxAttempts, string failureReason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ranking of offer {OfferId} failed after {Attempts} attempts: {FailureReason}")]
    private static partial void LogFailed(ILogger logger, long offerId, int attempts, string failureReason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ranking of offer {OfferId} deferred: the LLM request failed on attempt {Attempt} (HTTP status {Status})")]
    private static partial void LogDeferred(ILogger logger, long offerId, int attempt, int? status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ranking prefilter skipped: {Reason}")]
    private static partial void LogPrefilterSkipped(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ranking run: {Processed} processed ({Scored} scored, {Failed} failed, {ScreenedOut} screened out), {Prefiltered} prefiltered, {Deferred} deferred, {Rejected} rejected, {Ineligible} ineligible, {Skipped} skipped; total cost {TotalCostUsd} USD (screening {ScreeningCostUsd} USD), {CostPerThousandOffersUsd} USD per 1,000 offers, {CallsWithoutReportedCost} calls without reported cost")]
    private static partial void LogRunSummary(
        ILogger logger, int processed, int scored, int failed, int screenedOut, int prefiltered, int deferred, int rejected, int ineligible, int skipped,
        decimal totalCostUsd, decimal screeningCostUsd, decimal? costPerThousandOffersUsd, int callsWithoutReportedCost);
}
