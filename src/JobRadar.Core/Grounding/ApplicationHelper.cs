using System.Text.Json;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Ranking;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Grounding;

/// <summary>How one <see cref="ApplicationHelper.GenerateAsync"/> run ended.</summary>
public enum ApplicationHelperStatus
{
    /// <summary>At least one grounded claim was kept.</summary>
    Answered,

    /// <summary>No material, or no grounded claim left: nothing is shown rather than an invented answer.</summary>
    NotEnoughMaterial,

    /// <summary>The private-data guard is closed; nothing was read and no model was called.</summary>
    Locked,

    /// <summary>No offer has the id; no model was called.</summary>
    OfferNotFound,
}

/// <summary>
/// The grounded helper answer for one offer: only claims that cite a retrieved chunk they overlap, by section in answer
/// order, the removed counts per reason, a fixed failure reason code, the lock reason, the reported cost and the
/// retrieved chunks the claims may cite (empty unless answered). Private data: the claim and chunk texts are never
/// logged.
/// </summary>
public sealed record ApplicationHelperResult(
    ApplicationHelperStatus Status,
    IReadOnlyList<GroundedClaim> FitClaims,
    IReadOnlyList<GroundedClaim> TalkingPoints,
    IReadOnlyList<GroundedClaim> CoverLetter,
    IReadOnlyDictionary<string, int> RemovedCounts,
    string? FailureReason,
    PrivateDataLockReason LockReason,
    decimal? CostUsd,
    IReadOnlyList<RetrievedChunk>? Chunks = null)
{
    /// <summary>The claims the grounding validator removed (not counting cover-letter claims nobody asked for).</summary>
    public int RemovedCount => RemovedCounts
        .Where(r => !string.Equals(r.Key, CoverLetterNotRequestedReason, StringComparison.Ordinal))
        .Sum(r => r.Value);

    /// <summary>The failure reason when there was no material to send.</summary>
    public const string NoMaterialReason = "no_material";

    /// <summary>The failure reason when the model's claims all failed grounding.</summary>
    public const string NoGroundedClaimsReason = "no_grounded_claims";

    /// <summary>The removal reason of a cover-letter claim the caller did not ask for.</summary>
    public const string CoverLetterNotRequestedReason = "cover_letter_not_requested";

    internal static ApplicationHelperResult Empty(
        ApplicationHelperStatus status, string? reason, decimal? cost = null, IReadOnlyDictionary<string, int>? removed = null,
        PrivateDataLockReason lockReason = PrivateDataLockReason.None) =>
        new(status, [], [], [], removed ?? new Dictionary<string, int>(), reason, lockReason, cost);
}

/// <summary>The offer and the retrieved chunks of the owner's material the helper sends to the model.</summary>
public sealed record HelperMaterial(Offer Offer, IReadOnlyList<RetrievedChunk> Chunks);

/// <summary>Loads what the application helper needs for one offer: the seam unit tests replace.</summary>
public interface IApplicationHelperMaterial
{
    /// <summary>
    /// Looks up offer <paramref name="offerId"/>, brings the material index up to date and retrieves its chunks.
    /// Null when the offer is unknown. Throws <see cref="PrivateDataLockedException"/> when the guard is closed.
    /// </summary>
    Task<HelperMaterial?> LoadAsync(long offerId, CancellationToken cancellationToken);
}

/// <summary>
/// The database <see cref="IApplicationHelperMaterial"/>: the offer from <c>offers</c>, then
/// <see cref="MaterialIndexer.IndexAsync"/> and <see cref="IMaterialRetriever.RetrieveAsync"/>.
/// </summary>
public sealed class ApplicationHelperMaterial(
    OfferDbContext context, PrivateDataGuard guard, MaterialIndexer indexer, IMaterialRetriever retriever) : IApplicationHelperMaterial
{
    /// <inheritdoc />
    public async Task<HelperMaterial?> LoadAsync(long offerId, CancellationToken cancellationToken)
    {
        guard.EnsureOpenFor(context);
        var offer = await context.Offers.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == offerId, cancellationToken).ConfigureAwait(false);
        if (offer is null)
        {
            return null;
        }

        await indexer.IndexAsync(cancellationToken).ConfigureAwait(false);
        var chunks = await retriever.RetrieveAsync(offerId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new HelperMaterial(offer, chunks);
    }
}

/// <summary>
/// The grounded application helper (#140): for one offer, a fit summary, talking points and an optional cover letter
/// built only from the owner's retrieved material. It makes one profile-data (ZDR) JSON call to the
/// <see cref="LlmSteps.ApplicationHelper"/> step, parses the answer with <see cref="HelperAnswerParser"/> and keeps
/// only the claims <see cref="GroundingValidator"/> accepts. No material, or no grounded claim, gives
/// <see cref="ApplicationHelperStatus.NotEnoughMaterial"/>; a closed guard gives
/// <see cref="ApplicationHelperStatus.Locked"/>. The model call is not retried. Its span carries prompt metadata,
/// counts and the outcome only; nothing is logged.
/// </summary>
public sealed class ApplicationHelper(
    PrivateDataGuard guard,
    IApplicationHelperMaterial material,
    IChatClient client,
    IPromptProvider prompts,
    ProfileRedactionState? redaction = null)
{
    /// <summary>The name of the span of one helper run.</summary>
    public const string SpanName = "grounding.application_helper";

    /// <summary>The span tag of the number of retrieved chunks.</summary>
    public const string ChunkCountTag = "jobradar.helper.chunk_count";

    /// <summary>The span tag of the number of kept claims.</summary>
    public const string KeptCountTag = "jobradar.helper.kept_count";

    /// <summary>The span tag of the number of removed claims.</summary>
    public const string RemovedCountTag = "jobradar.helper.removed_count";

    /// <summary>The span tag of the outcome: <c>answered</c>, <c>locked</c>, <c>offer_not_found</c> or a failure reason.</summary>
    public const string OutcomeTag = "jobradar.helper.outcome";

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["claims"],
          "properties": {
            "claims": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["text", "section", "citations"],
                "properties": {
                  "text": { "type": "string" },
                  "section": { "type": "string", "enum": ["fit", "talking_point", "cover_letter"] },
                  "citations": { "type": "array", "items": { "type": "string" } }
                }
              }
            }
          }
        }
        """;

    private static readonly ChatResponseFormat AnswerFormat = ChatResponseFormat.ForJsonSchema(
        JsonSerializer.Deserialize<JsonElement>(SchemaJson), "application_helper", "Claims with the chunk ids they cite.");

    /// <summary>The embedded system prompt, from <c>Grounding/Prompts/application-helper.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <summary>Builds the grounded helper answer for offer <paramref name="offerId"/>.</summary>
    public async Task<ApplicationHelperResult> GenerateAsync(long offerId, bool includeCoverLetter, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var result = await RunAsync(offerId, includeCoverLetter, activity, cancellationToken).ConfigureAwait(false);
        SetResultTags(activity, result);
        return result;
    }

    /// <summary>
    /// Builds the grounded helper answer for an offer given as text with the chunks supplied by the caller (the
    /// grounding eval, #142): no database, no retrieval and no private-data guard, since the caller owns the input.
    /// The model call, parsing and grounding are the same as for <see cref="GenerateAsync(long, bool, CancellationToken)"/>.
    /// </summary>
    public async Task<ApplicationHelperResult> GenerateAsync(
        string offerText, IReadOnlyList<RetrievedChunk> chunks, bool includeCoverLetter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offerText);
        ArgumentNullException.ThrowIfNull(chunks);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var result = await AnswerAsync(new { text = offerText }, chunks, includeCoverLetter, activity, cancellationToken).ConfigureAwait(false);
        SetResultTags(activity, result);
        return result;
    }

    private static void SetResultTags(System.Diagnostics.Activity? activity, ApplicationHelperResult result)
    {
        activity?.SetTag(KeptCountTag, result.FitClaims.Count + result.TalkingPoints.Count + result.CoverLetter.Count);
        activity?.SetTag(RemovedCountTag, result.RemovedCounts.Values.Sum());
        activity?.SetTag(OutcomeTag, result.Status switch
        {
            ApplicationHelperStatus.Answered => "answered",
            ApplicationHelperStatus.Locked => "locked",
            ApplicationHelperStatus.OfferNotFound => "offer_not_found",
            _ => result.FailureReason,
        });
    }

    private async Task<ApplicationHelperResult> RunAsync(
        long offerId, bool includeCoverLetter, System.Diagnostics.Activity? activity, CancellationToken cancellationToken)
    {
        HelperMaterial? loaded;
        try
        {
            guard.EnsureOpen();
            loaded = await material.LoadAsync(offerId, cancellationToken).ConfigureAwait(false);
        }
        catch (PrivateDataLockedException locked)
        {
            return ApplicationHelperResult.Empty(ApplicationHelperStatus.Locked, null, lockReason: locked.Reason);
        }

        if (loaded is null)
        {
            return ApplicationHelperResult.Empty(ApplicationHelperStatus.OfferNotFound, null);
        }

        var offer = loaded.Offer;
        var offerInput = new
        {
            title = offer.Title,
            company = offer.Company,
            seniority = offer.Seniority,
            required_skills = offer.RequiredSkills,
            nice_to_have_skills = offer.NiceToHaveSkills,
        };
        return await AnswerAsync(offerInput, loaded.Chunks, includeCoverLetter, activity, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ApplicationHelperResult> AnswerAsync(
        object offerInput, IReadOnlyList<RetrievedChunk> chunks, bool includeCoverLetter, System.Diagnostics.Activity? activity,
        CancellationToken cancellationToken)
    {
        activity?.SetTag(ChunkCountTag, chunks.Count);
        if (chunks.Count == 0)
        {
            return ApplicationHelperResult.Empty(ApplicationHelperStatus.NotEnoughMaterial, ApplicationHelperResult.NoMaterialReason);
        }

        // Redacted before anything that carries it (the chat span, logs) can be emitted.
        foreach (var chunk in chunks)
        {
            redaction?.Add(chunk.Text);
        }

        var prompt = await prompts.GetAsync(EmbeddedPrompts.ApplicationHelper, cancellationToken).ConfigureAwait(false);
        prompt.SetTags(activity);
        var input = JsonSerializer.Serialize(new
        {
            offer = offerInput,
            include_cover_letter = includeCoverLetter,
            chunks = chunks.Select(c => new { id = c.ChunkId, text = c.Text }),
        });
        ChatMessage[] messages = [new(ChatRole.System, prompt.Text), new(ChatRole.User, input)];
        var options = new ChatOptions { ResponseFormat = AnswerFormat }.WithProfileData();
        var response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        var cost = RankingJob.ReportedCost(response);

        var parsed = HelperAnswerParser.Parse(response.Text);
        if (parsed.Answer is not { } answer)
        {
            return ApplicationHelperResult.Empty(ApplicationHelperStatus.NotEnoughMaterial, parsed.FailureReason, cost);
        }

        var notRequested = 0;
        if (!includeCoverLetter)
        {
            notRequested = answer.Claims.Count(c => c.Section == ClaimSection.CoverLetter);
            answer = new HelperAnswer(answer.Claims.Where(c => c.Section != ClaimSection.CoverLetter).ToList());
        }

        var grounded = GroundingValidator.Validate(answer, chunks.Select(c => c.ToGroundingSource()).ToList());
        var removed = new Dictionary<string, int>(grounded.RemovedCounts, StringComparer.Ordinal)
        {
            [ApplicationHelperResult.CoverLetterNotRequestedReason] = notRequested,
        };
        var kept = grounded.KeptAnswer.Claims;
        if (kept.Count == 0)
        {
            return ApplicationHelperResult.Empty(
                ApplicationHelperStatus.NotEnoughMaterial, ApplicationHelperResult.NoGroundedClaimsReason, cost, removed);
        }

        return new ApplicationHelperResult(
            ApplicationHelperStatus.Answered,
            kept.Where(c => c.Section == ClaimSection.Fit).ToList(),
            kept.Where(c => c.Section == ClaimSection.TalkingPoint).ToList(),
            kept.Where(c => c.Section == ClaimSection.CoverLetter).ToList(),
            removed,
            null,
            PrivateDataLockReason.None,
            cost,
            chunks);
    }

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Grounding.Prompts.application-helper.md";
        using var stream = typeof(ApplicationHelper).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>Registers the application helper (#140).</summary>
public static class ApplicationHelperServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="ApplicationHelper"/> and its database <see cref="IApplicationHelperMaterial"/> (both scoped),
    /// with the material indexer and retriever. It needs AddJobRadarDatabase, AddJobRadarLlm (the keyed
    /// application-helper chat client), AddJobRadarPrompts and the <see cref="PrivateDataGuard"/>; the telemetry
    /// redaction state is used when registered. Safe to call more than once.
    /// </summary>
    public static IServiceCollection AddJobRadarApplicationHelper(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddJobRadarMaterialIndexer();
        services.AddJobRadarMaterialRetriever();
        services.TryAddScoped<IApplicationHelperMaterial, ApplicationHelperMaterial>();
        services.TryAddScoped(provider => new ApplicationHelper(
            provider.GetRequiredService<PrivateDataGuard>(),
            provider.GetRequiredService<IApplicationHelperMaterial>(),
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.ApplicationHelper),
            provider.GetRequiredService<IPromptProvider>(),
            provider.GetService<ProfileRedactionState>()));
        return services;
    }
}
