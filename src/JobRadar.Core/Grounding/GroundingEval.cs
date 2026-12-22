using System.Text.Json;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Redaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Grounding;

/// <summary>
/// The <c>GroundingEval</c> settings (#142): the case file, in a checkout of the private job-radar-evals repo (never
/// this repo; there is no default), and the pass bars.
/// </summary>
public sealed class GroundingEvalOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "GroundingEval";

    /// <summary>The case JSON file. Blank means the eval cannot run.</summary>
    public string? CasesPath { get; set; }

    /// <summary>The pass bars.</summary>
    public GroundingEvalThresholds Thresholds { get; set; } = new();
}

/// <summary>The bars a run must reach. The share after removal must always be 1, whatever is configured here.</summary>
public sealed class GroundingEvalThresholds
{
    /// <summary>The least overall share of claims traceable to a cited chunk before the validator removes any.</summary>
    public double MinTraceableShareBeforeRemoval { get; set; } = 0.9;

    /// <summary>The least overall mean 1–5 relevance of the kept claims; no judged claim at all fails.</summary>
    public double MinMeanRelevance { get; set; } = 3.5;
}

/// <summary>One chunk of a case's made-up or private material.</summary>
public sealed record GroundingEvalChunk(string Id, string Text);

/// <summary>One eval case: an offer's text and the material chunks the helper may cite.</summary>
public sealed record GroundingEvalCase(string Id, string OfferText, IReadOnlyList<GroundingEvalChunk> Chunks);

/// <summary>Thrown by <see cref="GroundingEvalCases.Load"/> with a fixed reason code, never file content.</summary>
public sealed class GroundingEvalCasesException(string reason) : Exception($"The grounding eval cases cannot be used ({reason}).")
{
    /// <summary>The reason code.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Loads the case file: <c>{"cases":[{"id","offer_text","chunks":[{"id","text"}]}]}</c>.</summary>
public static class GroundingEvalCases
{
    /// <summary>The reason code of a file that is not valid case JSON.</summary>
    public const string InvalidReason = "cases_file_invalid";

    /// <summary>Reads and validates the cases at <paramref name="path"/>; throws <see cref="GroundingEvalCasesException"/>.</summary>
    public static IReadOnlyList<GroundingEvalCase> Load(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("cases", out var cases)
                || cases.ValueKind != JsonValueKind.Array
                || cases.GetArrayLength() == 0)
            {
                throw new GroundingEvalCasesException(InvalidReason);
            }

            return cases.EnumerateArray().Select(Case).ToList();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new GroundingEvalCasesException(InvalidReason);
        }
    }

    private static GroundingEvalCase Case(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("chunks", out var chunks) || chunks.ValueKind != JsonValueKind.Array)
        {
            throw new GroundingEvalCasesException(InvalidReason);
        }

        return new GroundingEvalCase(
            RequiredText(element, "id"),
            RequiredText(element, "offer_text"),
            chunks.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.Object
                ? new GroundingEvalChunk(RequiredText(c, "id"), RequiredText(c, "text"))
                : throw new GroundingEvalCasesException(InvalidReason)).ToList());
    }

    private static string RequiredText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new GroundingEvalCasesException(InvalidReason);
}

/// <summary>
/// The measures of one case: all claims of the helper's answer before removal, the claims the validator kept, how
/// many of those pass a second validation (the after-removal invariant), the judge's 1–5 scores of the kept claims
/// and the judge replies that were not a valid score. <see cref="Error"/> is the helper's exception type, when it threw.
/// </summary>
public sealed record GroundingEvalCaseResult(
    string Id, int Claims, int Kept, int KeptAfterRevalidation, IReadOnlyList<int> Scores, int JudgeFailed, string? Error = null)
{
    /// <summary>The case of a helper run that threw: no claims.</summary>
    public static GroundingEvalCaseResult Failed(string id, string error) => new(id, 0, 0, 0, [], 0, error);
}

/// <summary>The measures of a whole run: the case counts summed, the shares and the claim-weighted mean relevance.</summary>
public sealed record GroundingEvalTotals(int Claims, int Kept, int KeptAfterRevalidation, IReadOnlyList<int> Scores, int JudgeFailed)
{
    /// <summary>Kept claims over all claims; null when there was no claim.</summary>
    public double? TraceableBefore => Claims == 0 ? null : (double)Kept / Claims;

    /// <summary>Kept claims that pass validation again over the kept claims; null when none was kept.</summary>
    public double? TraceableAfter => Kept == 0 ? null : (double)KeptAfterRevalidation / Kept;

    /// <summary>The mean judge score; null when no claim was judged.</summary>
    public double? RelevanceMean => Scores.Count == 0 ? null : Scores.Average();

    /// <summary>The measures of one case.</summary>
    public static GroundingEvalTotals Of(GroundingEvalCaseResult result) =>
        new(result.Claims, result.Kept, result.KeptAfterRevalidation, result.Scores, result.JudgeFailed);

    /// <summary>The sums over <paramref name="results"/>; a zero-claim case adds nothing.</summary>
    public static GroundingEvalTotals Overall(IEnumerable<GroundingEvalCaseResult> results)
    {
        var list = results.ToList();
        return new GroundingEvalTotals(
            list.Sum(r => r.Claims),
            list.Sum(r => r.Kept),
            list.Sum(r => r.KeptAfterRevalidation),
            list.SelectMany(r => r.Scores).ToList(),
            list.Sum(r => r.JudgeFailed));
    }

    /// <summary>
    /// Whether the run passes: the share after removal is exactly 1 (whatever the thresholds), the share before removal
    /// reaches <see cref="GroundingEvalThresholds.MinTraceableShareBeforeRemoval"/> and the mean relevance reaches
    /// <see cref="GroundingEvalThresholds.MinMeanRelevance"/>. A null measure fails.
    /// </summary>
    public bool Passes(GroundingEvalThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        return TraceableAfter is >= 1.0
            && TraceableBefore is { } before && before >= thresholds.MinTraceableShareBeforeRemoval
            && RelevanceMean is { } relevance && relevance >= thresholds.MinMeanRelevance;
    }
}

/// <summary>
/// The grounding eval (#142): runs <see cref="ApplicationHelper"/> on one case's offer text and chunks, measures the
/// claims traceable before and after the validator's removal, and asks the <see cref="LlmSteps.GroundingJudge"/> step
/// for the 1–5 relevance of each kept claim to the offer, one profile-data (ZDR) call per claim. A judge reply other
/// than <c>{"score": n}</c> with a whole n from 1 to 5, or a judge call that fails, counts as a judge failure. Holds no
/// case text in anything it returns.
/// </summary>
public sealed class GroundingEval(ApplicationHelper helper, IChatClient judge, IPromptProvider prompts)
{
    /// <summary>The name of the root span of an eval run.</summary>
    public const string SpanName = "grounding-eval";

    private static readonly ChatResponseFormat JudgeFormat = ChatResponseFormat.ForJsonSchema(
        JsonSerializer.Deserialize<JsonElement>("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["score"],
              "properties": { "score": { "type": "integer", "minimum": 1, "maximum": 5 } }
            }
            """),
        "grounding_judge",
        "The 1-5 relevance of the claim to the offer.");

    /// <summary>The embedded judge prompt, from <c>Grounding/Prompts/grounding-judge.md</c>.</summary>
    public static string JudgePrompt { get; } = LoadPrompt();

    /// <summary>Evaluates one case. A helper failure propagates; a judge failure is counted.</summary>
    public async Task<GroundingEvalCaseResult> RunCaseAsync(GroundingEvalCase evalCase, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        var chunks = evalCase.Chunks.Select(c => new RetrievedChunk(c.Id, "eval", c.Text, 1.0)).ToList();
        var result = await helper.GenerateAsync(evalCase.OfferText, chunks, includeCoverLetter: true, cancellationToken).ConfigureAwait(false);
        var kept = result.FitClaims.Concat(result.TalkingPoints).Concat(result.CoverLetter).ToList();
        var total = kept.Count + result.RemovedCounts.Values.Sum();
        var revalidated = GroundingValidator.Validate(new HelperAnswer(kept), chunks.Select(c => c.ToGroundingSource()).ToList());

        var scores = new List<int>();
        var failed = 0;
        if (kept.Count > 0)
        {
            var prompt = await prompts.GetAsync(EmbeddedPrompts.GroundingJudge, cancellationToken).ConfigureAwait(false);
            foreach (var claim in kept)
            {
                if (await JudgeAsync(prompt.Text, evalCase.OfferText, claim.Text, cancellationToken).ConfigureAwait(false) is { } score)
                {
                    scores.Add(score);
                }
                else
                {
                    failed++;
                }
            }
        }

        return new GroundingEvalCaseResult(evalCase.Id, total, kept.Count, revalidated.KeptCount, scores, failed);
    }

    /// <summary>The score in a judge reply: <c>{"score": n}</c> with a whole n from 1 to 5, otherwise null.</summary>
    public static int? ParseScore(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(reply);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("score", out var score)
                && score.ValueKind == JsonValueKind.Number
                && score.TryGetInt32(out var value)
                && value is >= 1 and <= 5
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<int?> JudgeAsync(string prompt, string offerText, string claim, CancellationToken cancellationToken)
    {
        var input = JsonSerializer.Serialize(new { offer_text = offerText, claim });
        ChatMessage[] messages = [new(ChatRole.System, prompt), new(ChatRole.User, input)];
        var options = new ChatOptions { ResponseFormat = JudgeFormat }.WithProfileData();
        try
        {
            var response = await judge.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            return ParseScore(response.Text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The claim is left out of the mean and counted as a judge failure; nothing of the exception is kept.
            return null;
        }
    }

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Grounding.Prompts.grounding-judge.md";
        using var stream = typeof(GroundingEval).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>Registers the grounding eval (#142).</summary>
public static class GroundingEvalServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="GroundingEval"/> with its own <see cref="ApplicationHelper"/> over the keyed application-helper
    /// and grounding-judge chat clients. The eval's helper only takes cases given as text: it has no database material
    /// source. Needs AddJobRadarLlm, AddJobRadarPrompts and the <see cref="PrivateDataGuard"/>; the telemetry
    /// redaction state is used when registered.
    /// </summary>
    public static IServiceCollection AddJobRadarGroundingEval(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddJobRadarPrivateDataGuard();
        services.TryAddSingleton(provider => new GroundingEval(
            new ApplicationHelper(
                provider.GetRequiredService<PrivateDataGuard>(),
                new NoDatabaseMaterial(),
                provider.GetRequiredKeyedService<IChatClient>(LlmSteps.ApplicationHelper),
                provider.GetRequiredService<IPromptProvider>(),
                provider.GetService<ProfileRedactionState>()),
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.GroundingJudge),
            provider.GetRequiredService<IPromptProvider>()));
        return services;
    }

    /// <summary>The eval reads no offer from a database: an offer-id run is refused.</summary>
    private sealed class NoDatabaseMaterial : IApplicationHelperMaterial
    {
        public Task<HelperMaterial?> LoadAsync(long offerId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The grounding eval runs on cases given as text only.");
    }
}
