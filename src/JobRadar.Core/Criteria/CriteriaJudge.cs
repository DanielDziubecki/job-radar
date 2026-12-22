using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;

namespace JobRadar.Core.Criteria;

/// <summary>Judges one offer text against a source's non-numeric criteria. A salary floor is never sent; code compares it.</summary>
public interface ICriteriaJudge
{
    /// <summary>
    /// One verdict per non-numeric criterion of <paramref name="criteria"/>, with the reported cost, or one typed
    /// failure with no verdicts. Never throws for a failed call or a bad answer; only the caller's own cancellation
    /// propagates.
    /// </summary>
    Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken);
}

/// <summary>The judge's answer to one criterion.</summary>
public enum CriterionAnswer
{
    /// <summary>The offer meets the criterion.</summary>
    Meets,

    /// <summary>The offer fails the criterion.</summary>
    Fails,

    /// <summary>The offer does not say enough to decide.</summary>
    Unclear,
}

/// <summary>Whether a criterion got an answer or the model refused it.</summary>
public enum CriterionVerdictStatus
{
    /// <summary>The criterion has an answer and its probabilities.</summary>
    Answered,

    /// <summary>The model refused this criterion; it has no answer.</summary>
    Refused,
}

/// <summary>The typed failures of a judge call; none carries request or response text.</summary>
public enum CriteriaJudgeFailure
{
    /// <summary>A setting the judge needs (model, key, base URL or limit) is missing or invalid; nothing was sent.</summary>
    NotConfigured,

    /// <summary>A transport error or a timeout the caller did not request.</summary>
    Unreachable,

    /// <summary>The API answered with a non-success HTTP status.</summary>
    ErrorStatus,

    /// <summary>The API answered 200 with a body the judge does not know.</summary>
    UnknownAnswerShape,

    /// <summary>The request body is over <c>Llm:Limits:CriteriaJudge:MaxInputTokens</c>; nothing was sent.</summary>
    InputTooLarge,
}

/// <summary>The probability of each answer, each between 0 and 1, as the model sent them.</summary>
public sealed record CriterionProbabilities(double Meets, double Fails, double Unclear);

/// <summary>The verdict on one criterion: an answer with its probabilities, or a refusal with neither.</summary>
public sealed record CriterionVerdict(string CriterionId, CriterionVerdictStatus Status, CriterionAnswer? Answer, CriterionProbabilities? Probabilities);

/// <summary>
/// The outcome of <see cref="ICriteriaJudge.JudgeAsync"/>: the verdicts and the reported cost in USD, or a
/// <see cref="Failure"/> with no verdicts. <see cref="Status"/> is the HTTP status of an <see cref="CriteriaJudgeFailure.ErrorStatus"/>;
/// <see cref="Setting"/> names the setting of a <see cref="CriteriaJudgeFailure.NotConfigured"/> or <see cref="CriteriaJudgeFailure.InputTooLarge"/>.
/// </summary>
public sealed record CriteriaJudgment(
    IReadOnlyList<CriterionVerdict> Verdicts, decimal Cost, CriteriaJudgeFailure? Failure, int? Status = null, string? Setting = null)
{
    /// <summary>Whether the call gave verdicts.</summary>
    public bool Succeeded => Failure is null;

    internal static CriteriaJudgment Fail(CriteriaJudgeFailure failure, int? status = null, string? setting = null) =>
        new([], 0m, failure, status, setting);
}

/// <summary>
/// The criteria judge on OpenRouter's Decisions API (<c>POST /api/alpha/decisions</c>, see docs/CRITERIA_JUDGE.md):
/// one zero-data-retention request per offer, the offer text in <c>state</c> only, one <c>choice</c> question per
/// non-numeric criterion built from the embedded <c>criteria-judge.md</c> template. Sends through the "OpenRouter"
/// <see cref="HttpClient"/> with the key from <see cref="ILlmApiKeyProvider"/>. Its span carries the model and the
/// cost, never content.
/// </summary>
public sealed class OpenRouterDecisionsJudge(LlmOptions options, ILlmApiKeyProvider keyProvider, IHttpClientFactory httpClientFactory) : ICriteriaJudge
{
    /// <summary>The path of the Decisions API on the base URL's host.</summary>
    public const string DecisionsPath = "/api/alpha/decisions";

    /// <summary>The template's one placeholder.</summary>
    public const string Placeholder = "{criterion}";

    private static readonly string[] Options = ["meets", "fails", "unclear"];

    /// <summary>The embedded question template (<c>Criteria/Prompts/criteria-judge.md</c>).</summary>
    public static string QuestionTemplate { get; } = LoadTemplate();

    /// <summary>The fixed meaning of each answer option, sent in every question's <c>criteria</c>.</summary>
    public static IReadOnlyDictionary<string, string> AnswerMeanings { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["meets"] = "The offer satisfies the criterion.",
        ["fails"] = "The offer contradicts the criterion.",
        ["unclear"] = "The offer does not say enough to decide.",
    };

    /// <summary>The question instructions of one criterion: the template with only its description filled in.</summary>
    public static string QuestionFor(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        return QuestionTemplate.Replace(Placeholder, description, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public async Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offerText);
        ArgumentNullException.ThrowIfNull(criteria);
        var judged = criteria.Criteria.Where(c => c.Kind != SourceCriterionKind.SalaryFloor).ToList();
        if (judged.Count == 0)
        {
            return new CriteriaJudgment([], 0m, null);
        }

        var model = options.StepModel(LlmSteps.CriteriaJudge);
        if (model is null)
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.NotConfigured, setting: LlmOptions.StepModelSetting(LlmSteps.CriteriaJudge));
        }

        var key = keyProvider.GetApiKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.NotConfigured, setting: LlmOptions.ApiKeySetting);
        }

        if (options.ValidateBaseUrl(out var baseUri) is not null || baseUri is null)
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.NotConfigured, setting: LlmOptions.BaseUrlSetting);
        }

        int maxBytes;
        try
        {
            maxBytes = options.CriteriaJudgeMaxInputBytes();
        }
        catch (LlmNotConfiguredException notConfigured)
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.NotConfigured, setting: notConfigured.Setting);
        }

        var body = RequestBody(model, offerText, judged);
        if (body.Length > maxBytes)
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.InputTooLarge, setting: LlmLimits.MaxInputTokensSetting(LlmSteps.CriteriaJudge));
        }

        using var activity = OpenRouterConnection.StartSpan("decisions", model);
        var result = await SendAsync(new Uri($"{baseUri.Scheme}://{baseUri.Authority}{DecisionsPath}"), key, body, judged, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure)
        {
            activity?.SetStatus(ActivityStatusCode.Error, failure.ToString());
        }
        else
        {
            activity?.SetTag("gen_ai.usage.cost", (double)result.Cost);
        }

        return result;
    }

    private async Task<CriteriaJudgment> SendAsync(
        Uri endpoint, string key, byte[] body, IReadOnlyList<SourceCriterion> judged, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        try
        {
            var client = httpClientFactory.CreateClient(OpenRouterConnection.HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return CriteriaJudgment.Fail(CriteriaJudgeFailure.ErrorStatus, status: (int)response.StatusCode);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return Parse(bytes, judged);
        }
        catch (Exception exception) when (!OpenRouterConnection.CanceledByCaller(exception, cancellationToken))
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.Unreachable);
        }
    }

    private static byte[] RequestBody(string model, string offerText, IReadOnlyList<SourceCriterion> judged)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WriteString("state", offerText);
            writer.WriteStartObject("questions");
            foreach (var criterion in judged)
            {
                writer.WriteStartObject(criterion.Id);
                writer.WriteString("type", "choice");
                writer.WriteString("instructions", QuestionFor(criterion.Description));
                writer.WriteStartObject("criteria");
                foreach (var (option, meaning) in AnswerMeanings)
                {
                    writer.WriteString(option, meaning);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteStartObject("provider");
            writer.WriteBoolean("zdr", true);
            writer.WriteString("data_collection", "deny");
            writer.WriteBoolean("allow_fallbacks", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static CriteriaJudgment Parse(byte[] body, IReadOnlyList<SourceCriterion> judged)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("answers", out var answers)
                || answers.ValueKind != JsonValueKind.Object)
            {
                return CriteriaJudgment.Fail(CriteriaJudgeFailure.UnknownAnswerShape);
            }

            var requested = judged.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var found = new Dictionary<string, CriterionVerdict>(StringComparer.Ordinal);
            foreach (var answer in answers.EnumerateObject())
            {
                if (!requested.Contains(answer.Name) || found.ContainsKey(answer.Name)
                    || ReadVerdict(answer.Name, answer.Value) is not { } verdict)
                {
                    return CriteriaJudgment.Fail(CriteriaJudgeFailure.UnknownAnswerShape);
                }

                found[answer.Name] = verdict;
            }

            if (found.Count != requested.Count || ReadCost(root) is not { } cost)
            {
                return CriteriaJudgment.Fail(CriteriaJudgeFailure.UnknownAnswerShape);
            }

            return new CriteriaJudgment(judged.Select(c => found[c.Id]).ToList(), cost, null);
        }
        catch (JsonException)
        {
            return CriteriaJudgment.Fail(CriteriaJudgeFailure.UnknownAnswerShape);
        }
    }

    private static CriterionVerdict? ReadVerdict(string id, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        if (type.GetString() == "refusal")
        {
            return new CriterionVerdict(id, CriterionVerdictStatus.Refused, null, null);
        }

        if (type.GetString() != "choice"
            || !answer.TryGetProperty("choice", out var choice) || choice.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var index = Array.IndexOf(Options, choice.GetString());
        if (index < 0
            || !answer.TryGetProperty("probabilities", out var probabilities) || probabilities.ValueKind != JsonValueKind.Object
            || Probability(probabilities, "meets") is not { } meets
            || Probability(probabilities, "fails") is not { } fails
            || Probability(probabilities, "unclear") is not { } unclear)
        {
            return null;
        }

        return new CriterionVerdict(id, CriterionVerdictStatus.Answered, (CriterionAnswer)index, new CriterionProbabilities(meets, fails, unclear));
    }

    private static double? Probability(JsonElement probabilities, string option) =>
        probabilities.TryGetProperty(option, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number) && number is >= 0 and <= 1
            ? number
            : null;

    /// <summary>The reported <c>usage.cost</c>: 0 when no usage is reported, null when it is not a number of at least 0.</summary>
    private static decimal? ReadCost(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage))
        {
            return 0m;
        }

        if (usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!usage.TryGetProperty("cost", out var cost))
        {
            return 0m;
        }

        return cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var value) && value >= 0 ? value : null;
    }

    private static string LoadTemplate()
    {
        const string name = "JobRadar.Core.Criteria.Prompts.criteria-judge.md";
        using var stream = typeof(OpenRouterDecisionsJudge).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }
}
