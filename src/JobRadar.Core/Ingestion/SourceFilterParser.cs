using System.Diagnostics;
using System.Text.Json;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// The outcome of <see cref="SourceFilterParser.ParseAsync"/>: the criteria and the parts of the filter text the model
/// could not use (each exactly as it appears in the text), or a fixed <see cref="FailureReason"/> code with no criteria.
/// </summary>
public sealed record SourceFilterResult(SourceCriteria? Criteria, IReadOnlyList<string> Unusable, string? FailureReason)
{
    /// <summary>Whether the filter was read.</summary>
    public bool Succeeded => FailureReason is null;

    internal static SourceFilterResult Fail(string reason) => new(null, [], reason);
}

/// <summary>The fixed failure codes of <see cref="SourceFilterResult"/>; none holds text from the filter or the answer.</summary>
public static class SourceFilterFailures
{
    /// <summary>The filter text is blank; no call was made.</summary>
    public const string FilterBlank = "filter_blank";

    /// <summary>A setting the step needs (key, base URL, model or limit) is missing or invalid.</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>The model call failed.</summary>
    public const string RequestFailed = "request_failed";

    /// <summary>The request was over the step's input limit and was not sent.</summary>
    public const string InputTooLarge = LlmInputTooLargeException.ReasonCode;

    /// <summary>The answer is empty, not JSON, or not a JSON object.</summary>
    public const string AnswerInvalid = "answer_invalid";

    /// <summary>The answer is a JSON object that breaks the schema or a domain rule.</summary>
    public const string AnswerOutOfSchema = "answer_out_of_schema";
}

/// <summary>
/// Reads the owner's plain-text board filter into <see cref="SourceCriteria"/> with one structured call on the
/// <see cref="LlmSteps.SourceFilter"/> step (marked as profile data, so ZDR). Code validates the answer and assigns
/// the ids <c>c1</c>, <c>c2</c>, … in answer order. Never throws for a failed call or a bad answer: only the
/// caller's own cancellation propagates. Its span carries the outcome code and counts, never text.
/// </summary>
public sealed class SourceFilterParser(IChatClient client, IPromptProvider prompts)
{
    /// <summary>The name of the parser's span.</summary>
    public const string SpanName = "source-filter";

    /// <summary>The span tag holding the outcome: <c>success</c> or a <see cref="SourceFilterFailures"/> code.</summary>
    public const string OutcomeTag = "jobradar.source_filter.outcome";

    // The search fields each board kind's adapter may send for a full-cover criterion. No current kind has any (#366):
    // the justjoin.it and No Fluff Jobs adapters that had them are gone, and their kinds are legacy rows only.
    private static readonly Dictionary<string, string[]> BoardFields = new(StringComparer.OrdinalIgnoreCase);

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["criteria", "unusable"],
          "properties": {
            "criteria": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["kind", "description", "salary", "board_field"],
                "properties": {
                  "kind": { "type": "string", "enum": ["Contract", "WorkMode", "SalaryFloor", "Skill", "Location", "Seniority", "Other"] },
                  "description": { "type": "string" },
                  "salary": {
                    "type": ["object", "null"],
                    "additionalProperties": false,
                    "required": ["amount", "currency", "period"],
                    "properties": {
                      "amount": { "type": "number" },
                      "currency": { "type": "string" },
                      "period": { "type": "string", "enum": ["Hour", "Day", "Month", "Year"] }
                    }
                  },
                  "board_field": {
                    "type": ["object", "null"],
                    "additionalProperties": false,
                    "required": ["name", "value", "covers_fully"],
                    "properties": {
                      "name": { "type": "string" },
                      "value": { "type": "string" },
                      "covers_fully": { "type": "boolean" }
                    }
                  }
                }
              }
            },
            "unusable": { "type": "array", "items": { "type": "string" } }
          }
        }
        """;

    /// <summary>The JSON schema the model must answer with, sent as the response format.</summary>
    public static ChatResponseFormat ResponseFormat { get; } = ChatResponseFormat.ForJsonSchema(
        JsonDocument.Parse(SchemaJson).RootElement.Clone(),
        "source_filter",
        "The criteria of the owner's job board filter and the parts that could not be used.");

    /// <summary>The embedded prompt, from <c>Ingestion/Prompts/source-filter.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <summary>The board's own search fields a criterion may name, for <paramref name="boardKind"/> (none for other kinds).</summary>
    public static IReadOnlyList<string> FieldsOf(string boardKind) =>
        BoardFields.TryGetValue(boardKind ?? string.Empty, out var fields) ? fields : [];

    /// <summary>The board fields <see cref="ParseAsync"/> offers per kind; <see cref="FieldsOf"/> unless a test sets it.</summary>
    internal Func<string, IReadOnlyList<string>> FieldLookup { get; init; } = FieldsOf;

    /// <summary>
    /// Reads <paramref name="filterText"/> for a board of <paramref name="boardKind"/> (a <c>KindName</c>), asking for
    /// the descriptions in the owner's <paramref name="language"/> (#305).
    /// </summary>
    public Task<SourceFilterResult> ParseAsync(string filterText, string boardKind, AppLanguage language, CancellationToken cancellationToken) =>
        TracedAsync(filterText, boardKind, FieldLookup(boardKind), language, cancellationToken);

    /// <summary>
    /// Reads <paramref name="filterText"/> with no board fields offered (#291), to confirm a new filter: no criterion of
    /// a successful result carries a <see cref="BoardField"/>; one the model returns anyway is dropped.
    /// </summary>
    public Task<SourceFilterResult> ParseWithoutBoardFieldsAsync(string filterText, AppLanguage language, CancellationToken cancellationToken) =>
        TracedAsync(filterText, string.Empty, null, language, cancellationToken);

    private async Task<SourceFilterResult> TracedAsync(
        string filterText, string boardKind, IReadOnlyList<string>? fields, AppLanguage language, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var result = await RunAsync(filterText, boardKind, fields, language, activity, cancellationToken).ConfigureAwait(false);
        activity?.SetTag(OutcomeTag, result.FailureReason ?? "success");
        activity?.SetTag("jobradar.source_filter.criteria", result.Criteria?.Criteria.Count ?? 0);
        activity?.SetTag("jobradar.source_filter.unusable", result.Unusable.Count);
        if (!result.Succeeded)
        {
            activity?.SetStatus(ActivityStatusCode.Error, result.FailureReason);
        }

        return result;
    }

    /// <summary>Validates <paramref name="answer"/> against the schema and the filter text.</summary>
    public static SourceFilterResult ParseAnswer(string? answer, string filterText, string boardKind) =>
        ParseAnswer(answer, filterText, FieldsOf(boardKind));

    /// <summary>Validates against <paramref name="fields"/>; null fields means none were offered and any is dropped.</summary>
    private static SourceFilterResult ParseAnswer(string? answer, string filterText, IReadOnlyList<string>? fields)
    {
        ArgumentNullException.ThrowIfNull(filterText);
        if (string.IsNullOrWhiteSpace(answer))
        {
            return SourceFilterResult.Fail(SourceFilterFailures.AnswerInvalid);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return SourceFilterResult.Fail(SourceFilterFailures.AnswerInvalid);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return SourceFilterResult.Fail(SourceFilterFailures.AnswerInvalid);
            }

            try
            {
                return Validate(document.RootElement, filterText, fields);
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException or ArgumentException or OutOfSchema)
            {
                // A broken rule, an undecodable string or a number out of range: nothing of the answer is kept.
                return SourceFilterResult.Fail(SourceFilterFailures.AnswerOutOfSchema);
            }
        }
    }

    private async Task<SourceFilterResult> RunAsync(
        string filterText, string boardKind, IReadOnlyList<string>? fields, AppLanguage language, Activity? activity, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filterText))
        {
            return SourceFilterResult.Fail(SourceFilterFailures.FilterBlank);
        }

        try
        {
            var prompt = await prompts.GetAsync(EmbeddedPrompts.SourceFilter, cancellationToken).ConfigureAwait(false);
            prompt.SetTags(activity);
            var input = JsonSerializer.Serialize(new
            {
                filter_text = filterText,
                board = boardKind,
                board_fields = fields ?? [],
                language = RankingJob.LanguageName(language),
            });
            ChatMessage[] messages = [new(ChatRole.System, prompt.Text), new(ChatRole.User, input)];
            var options = new ChatOptions { ResponseFormat = ResponseFormat }.WithProfileData();
            var response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            return ParseAnswer(response.Text, filterText, fields);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return SourceFilterResult.Fail(exception switch
            {
                LlmNotConfiguredException => SourceFilterFailures.NotConfigured,
                LlmInputTooLargeException => SourceFilterFailures.InputTooLarge,
                _ => SourceFilterFailures.RequestFailed,
            });
        }
    }

    private static SourceFilterResult Validate(JsonElement root, string filterText, IReadOnlyList<string>? fields)
    {
        var properties = Properties(root, required: ["criteria", "unusable"], optional: []);
        var criteriaElement = properties["criteria"];
        var unusableElement = properties["unusable"];
        if (criteriaElement.ValueKind != JsonValueKind.Array || unusableElement.ValueKind != JsonValueKind.Array)
        {
            throw new OutOfSchema();
        }

        var criteria = new List<SourceCriterion>();
        foreach (var item in criteriaElement.EnumerateArray())
        {
            criteria.Add(Criterion(item, $"c{criteria.Count + 1}", fields));
        }

        var unusable = new List<string>();
        foreach (var item in unusableElement.EnumerateArray())
        {
            var part = String(item).Trim();
            var at = part.Length == 0 ? -1 : filterText.IndexOf(part, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                throw new OutOfSchema();
            }

            unusable.Add(filterText.Substring(at, part.Length));
        }

        return new SourceFilterResult(new SourceCriteria(criteria), unusable, null);
    }

    private static SourceCriterion Criterion(JsonElement element, string id, IReadOnlyList<string>? fields)
    {
        var properties = Properties(element, required: ["kind", "description"], optional: ["salary", "board_field"]);
        var kind = String(properties["kind"]) switch
        {
            "Contract" => SourceCriterionKind.Contract,
            "WorkMode" => SourceCriterionKind.WorkMode,
            "SalaryFloor" => SourceCriterionKind.SalaryFloor,
            "Skill" => SourceCriterionKind.Skill,
            "Location" => SourceCriterionKind.Location,
            "Seniority" => SourceCriterionKind.Seniority,
            "Other" => SourceCriterionKind.Other,
            _ => throw new OutOfSchema(),
        };
        var description = String(properties["description"]).Trim();
        var salary = properties.TryGetValue("salary", out var salaryElement) && salaryElement.ValueKind != JsonValueKind.Null
            ? Salary(salaryElement)
            : null;
        var boardField = fields is not null && properties.TryGetValue("board_field", out var fieldElement) && fieldElement.ValueKind != JsonValueKind.Null
            ? Field(fieldElement, fields)
            : null;
        return new SourceCriterion(id, kind, description, salary, boardField);
    }

    private static SalaryFloor Salary(JsonElement element)
    {
        var properties = Properties(element, required: ["amount", "currency", "period"], optional: []);
        if (properties["amount"].ValueKind != JsonValueKind.Number)
        {
            throw new OutOfSchema();
        }

        var period = String(properties["period"]) switch
        {
            "Hour" => SalaryPeriod.Hour,
            "Day" => SalaryPeriod.Day,
            "Month" => SalaryPeriod.Month,
            "Year" => SalaryPeriod.Year,
            _ => throw new OutOfSchema(),
        };
        return new SalaryFloor(properties["amount"].GetDecimal(), String(properties["currency"]), period);
    }

    private static BoardField Field(JsonElement element, IReadOnlyList<string> fields)
    {
        var properties = Properties(element, required: ["name", "value", "covers_fully"], optional: []);
        var name = String(properties["name"]);
        if (!fields.Contains(name, StringComparer.Ordinal))
        {
            throw new OutOfSchema();
        }

        var covers = properties["covers_fully"].ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new OutOfSchema(),
        };
        return new BoardField(name, String(properties["value"]).Trim(), covers);
    }

    /// <summary>The properties of an object: every required one, no unknown or repeated one.</summary>
    private static Dictionary<string, JsonElement> Properties(JsonElement element, string[] required, string[] optional)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new OutOfSchema();
        }

        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if ((!required.Contains(property.Name, StringComparer.Ordinal) && !optional.Contains(property.Name, StringComparer.Ordinal))
                || !found.TryAdd(property.Name, property.Value))
            {
                throw new OutOfSchema();
            }
        }

        return required.All(found.ContainsKey) ? found : throw new OutOfSchema();
    }

    private static string String(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : throw new OutOfSchema();

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Ingestion.Prompts.source-filter.md";
        using var stream = typeof(SourceFilterParser).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Thrown inside validation for an answer that breaks the schema; never leaves the parser.</summary>
    private sealed class OutOfSchema : Exception
    {
    }
}

/// <summary>Registers the source-filter parser (#238).</summary>
public static class SourceFilterServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="SourceFilterParser"/> and <see cref="BoardFieldsStep"/> over the keyed <see cref="LlmSteps.SourceFilter"/> chat client. Needs
    /// AddJobRadarLlm and AddJobRadarPrompts.
    /// </summary>
    public static IServiceCollection AddJobRadarSourceFilter(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(provider => new SourceFilterParser(
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.SourceFilter),
            provider.GetRequiredService<IPromptProvider>()));
        services.TryAddSingleton(provider => new BoardFieldsStep(
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.SourceFilter),
            provider.GetRequiredService<IPromptProvider>()));
        return services;
    }
}
