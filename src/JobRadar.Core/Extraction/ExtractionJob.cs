using System.Data;
using System.Diagnostics;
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
}

/// <summary>
/// The outcome of one run. <see cref="Processed"/> = <see cref="Succeeded"/> + <see cref="Failed"/>.
/// <see cref="Deferred"/> offers hit an LLM request failure and are tried again next run; <see cref="Skipped"/>
/// offers were already extracted for their current content. <see cref="TotalCostUsd"/> sums every cost the model
/// reported (deferred offers included); <see cref="CallsWithoutReportedCost"/> counts responses without one.
/// <see cref="CostPerThousandOffersUsd"/> is the total cost per 1,000 processed offers, null when none was processed.
/// </summary>
public sealed record ExtractionRunSummary(
    int Processed,
    int Succeeded,
    int Failed,
    int Deferred,
    int Skipped,
    decimal TotalCostUsd,
    int CallsWithoutReportedCost,
    decimal? CostPerThousandOffersUsd);

/// <summary>
/// Sends each due raw offer (no <see cref="OfferExtraction"/> row, or one for another content hash) to the
/// <see cref="IChatClient"/> keyed <see cref="LlmSteps.Extraction"/> with the extraction prompt resolved once per run
/// through <see cref="IPromptProvider"/> (Langfuse, or the embedded extraction.md fallback) and a
/// JSON-schema response format. An answer that is not valid JSON or fails validation is retried up to
/// <see cref="ExtractionOptions.MaxAttempts"/> calls in total, then recorded as Failed. A valid answer is stored as
/// the raw offer's <see cref="Offer"/> with its salary ranges, together with a Succeeded outcome, in one transaction.
/// An <see cref="LlmInputTooLargeException"/> (the request is over the step's limit; nothing was sent) records the
/// offer as Failed with reason <c>input_too_large</c> after that one call, so it is skipped until its content changes.
/// An <see cref="LlmRequestFailedException"/> writes nothing for the offer, so the next run tries it again; an
/// <see cref="LlmNotConfiguredException"/> stops the run. Logs and spans carry ids and reason codes, never offer text.
/// </summary>
public sealed partial class ExtractionJob(
    IServiceScopeFactory scopes,
    IOptions<ExtractionOptions> options,
    IPromptProvider promptProvider,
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

    /// <summary>The extraction system prompt, embedded from <c>Extraction/Prompts/extraction.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <inheritdoc />
    public async Task<ExtractionRunSummary> RunAsync(CancellationToken cancellationToken)
    {
        var maxAttempts = options.Value.MaxAttempts;
        var tally = new Tally();
        List<DueOffer> due;
        int total;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();

            // Both queries read one snapshot, so offers ingested in between can't skew Skipped. The snapshot
            // ends before any model call.
            var snapshot = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using var snapshotScope = snapshot.ConfigureAwait(false);
            total = await context.RawOffers.CountAsync(cancellationToken).ConfigureAwait(false);
            due = await (
                from raw in context.RawOffers
                join extraction in context.OfferExtractions on raw.Id equals extraction.RawOfferId into extractions
                from extraction in extractions.DefaultIfEmpty()
                where extraction == null || extraction.ContentHash != raw.ContentHash
                orderby raw.Id
                select new DueOffer(raw.Id, raw.Source, raw.ExternalId, raw.Payload, raw.ContentHash))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await snapshot.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        tally.Skipped = total - due.Count;
        // One prompt resolution per run: every offer in this run is extracted with the same text and version.
        var prompt = await promptProvider.GetAsync(EmbeddedPrompts.Extraction, cancellationToken).ConfigureAwait(false);
        var clientScope = scopes.CreateAsyncScope();
        await using (clientScope.ConfigureAwait(false))
        {
            var client = clientScope.ServiceProvider.GetRequiredKeyedService<IChatClient>(LlmSteps.Extraction);
            foreach (var offer in due)
            {
                await ExtractAsync(client, prompt, offer, maxAttempts, tally, cancellationToken).ConfigureAwait(false);
            }
        }

        var processed = tally.Succeeded + tally.Failed;
        decimal? perThousand = processed == 0 ? null : tally.TotalCost / processed * 1000m;
        var summary = new ExtractionRunSummary(
            processed, tally.Succeeded, tally.Failed, tally.Deferred, tally.Skipped, tally.TotalCost, tally.CallsWithoutCost, perThousand);
        LogRunSummary(logger, summary.Processed, summary.Succeeded, summary.Failed, summary.Deferred, summary.Skipped,
            summary.TotalCostUsd, summary.CostPerThousandOffersUsd, summary.CallsWithoutReportedCost);
        return summary;
    }

    private async Task ExtractAsync(IChatClient client, PromptResolution prompt, DueOffer offer, int maxAttempts, Tally tally, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        activity?.SetTag("jobradar.raw_offer.id", offer.Id);
        prompt.SetTags(activity);
        decimal? offerCost = null;
        var attempts = 0;
        string? failureReason = null;
        ExtractedOffer? extracted = null;
        var messages = Messages(offer.Payload, prompt.Text);
        var chatOptions = new ChatOptions { ResponseFormat = ExtractedOfferParser.ResponseFormat };
        while (attempts < maxAttempts)
        {
            attempts++;
            ChatResponse response;
            try
            {
                response = await client.GetResponseAsync(messages, chatOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmRequestFailedException exception)
            {
                tally.Deferred++;
                activity?.SetTag("jobradar.extraction.attempts", attempts);
                activity?.SetTag("jobradar.extraction.status", "Deferred");
                activity?.SetStatus(ActivityStatusCode.Error, nameof(LlmRequestFailedException));
                LogDeferred(logger, offer.Id, offer.Source, offer.ExternalId, attempts, exception.Status);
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

            if (ReportedCost(response) is { } cost)
            {
                offerCost = (offerCost ?? 0m) + cost;
                tally.TotalCost += cost;
            }
            else
            {
                tally.CallsWithoutCost++;
            }

            var result = ExtractedOfferParser.Parse(response.Text, offer.Payload);
            if (result.Offer is { } valid)
            {
                extracted = valid;
                break;
            }

            failureReason = result.FailureReason ?? "invalid";
            LogAttemptRejected(logger, offer.Id, attempts, maxAttempts, failureReason);
        }

        activity?.SetTag("jobradar.extraction.attempts", attempts);
        var extractedAt = timeProvider.GetUtcNow().ToUniversalTime();
        if (extracted is not null)
        {
            await SaveSucceededAsync(offer, extracted, attempts, offerCost, extractedAt, cancellationToken).ConfigureAwait(false);
            tally.Succeeded++;
            activity?.SetTag("jobradar.extraction.status", nameof(ExtractionStatus.Succeeded));
            return;
        }

        var reason = failureReason ?? "invalid";
        await SaveFailedAsync(offer, attempts, reason, offerCost, extractedAt, cancellationToken).ConfigureAwait(false);
        tally.Failed++;
        activity?.SetTag("jobradar.extraction.status", nameof(ExtractionStatus.Failed));
        activity?.SetTag(FailureReasonTag, reason);
        activity?.SetStatus(ActivityStatusCode.Error, reason);
        LogFailed(logger, offer.Id, offer.Source, offer.ExternalId, attempts, reason);
    }

    private async Task SaveSucceededAsync(DueOffer offer, ExtractedOffer extracted, int attempts, decimal? cost, DateTimeOffset extractedAt, CancellationToken cancellationToken)
    {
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

    private async Task SaveFailedAsync(DueOffer offer, int attempts, string reason, decimal? cost, DateTimeOffset extractedAt, CancellationToken cancellationToken)
    {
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

    private static decimal? ReportedCost(ChatResponse response)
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

    private sealed record DueOffer(long Id, string Source, string ExternalId, string Payload, string ContentHash);

    private sealed class Tally
    {
        public int Succeeded { get; set; }

        public int Failed { get; set; }

        public int Deferred { get; set; }

        public int Skipped { get; set; }

        public decimal TotalCost { get; set; }

        public int CallsWithoutCost { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Extraction of raw offer {RawOfferId}: attempt {Attempt} of {MaxAttempts} rejected ({FailureReason})")]
    private static partial void LogAttemptRejected(ILogger logger, long rawOfferId, int attempt, int maxAttempts, string failureReason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Extraction of raw offer {RawOfferId} ({Source}/{ExternalId}) failed after {Attempts} attempts: {FailureReason}")]
    private static partial void LogFailed(ILogger logger, long rawOfferId, string source, string externalId, int attempts, string failureReason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Extraction of raw offer {RawOfferId} ({Source}/{ExternalId}) deferred: the LLM request failed on attempt {Attempt} (HTTP status {Status})")]
    private static partial void LogDeferred(ILogger logger, long rawOfferId, string source, string externalId, int attempt, int? status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Extraction run: {Processed} processed ({Succeeded} succeeded, {Failed} failed), {Deferred} deferred, {Skipped} skipped; total cost {TotalCostUsd} USD, {CostPerThousandOffersUsd} USD per 1,000 offers, {CallsWithoutReportedCost} calls without reported cost")]
    private static partial void LogRunSummary(ILogger logger, int processed, int succeeded, int failed, int deferred, int skipped, decimal totalCostUsd, decimal? costPerThousandOffersUsd, int callsWithoutReportedCost);
}
