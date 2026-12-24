using System.Diagnostics;
using System.Text.Json;
using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// The outcome of <see cref="BoardFieldsStep.AddAsync"/>: always the confirmed criteria (same ids, kinds,
/// descriptions, salaries and order). On success they carry the board fields of the answer; on a fallback every
/// <see cref="BoardField"/> is null and <see cref="FallbackReason"/> holds a <see cref="BoardFieldsFallbacks"/> code.
/// </summary>
public sealed record BoardFieldsResult(SourceCriteria Criteria, string? FallbackReason, int FieldsAdded, int EntriesIgnored)
{
    /// <summary>Whether the board fields were worked out.</summary>
    public bool Succeeded => FallbackReason is null;
}

/// <summary>The fixed fallback codes of <see cref="BoardFieldsResult"/>; none holds text from the criteria or the answer.</summary>
public static class BoardFieldsFallbacks
{
    /// <summary>The board kind has no search fields list; no call was made.</summary>
    public const string NoBoardFields = "no_board_fields";

    /// <summary>The confirmed criteria are empty; no call was made.</summary>
    public const string NoCriteria = "no_criteria";

    /// <summary>The model call failed.</summary>
    public const string RequestFailed = SourceFilterFailures.RequestFailed;

    /// <summary>A setting the step needs is missing or invalid.</summary>
    public const string NotConfigured = SourceFilterFailures.NotConfigured;

    /// <summary>The request was over the step's input limit and was not sent.</summary>
    public const string InputTooLarge = SourceFilterFailures.InputTooLarge;

    /// <summary>The answer is empty, not JSON, or not a JSON object.</summary>
    public const string AnswerInvalid = SourceFilterFailures.AnswerInvalid;

    /// <summary>The answer is a JSON object that breaks the schema.</summary>
    public const string AnswerOutOfSchema = SourceFilterFailures.AnswerOutOfSchema;
}

/// <summary>
/// Adds a board's own search fields to the owner's confirmed criteria without ever changing them (#291). One
/// structured call on the <see cref="LlmSteps.SourceFilter"/> step (profile data, so ZDR) gets only the criteria and the
/// board's <see cref="SourceFilterParser.FieldsOf"/> list; code copies each valid entry onto the criterion with its id.
/// Never throws for a failed call or a bad answer: only the caller's own cancellation propagates. Its span carries the
/// outcome code and counts, never text.
/// </summary>
public sealed class BoardFieldsStep(IChatClient client, IPromptProvider prompts)
{
    /// <summary>The name of the step's span.</summary>
    public const string SpanName = "board-fields";

    /// <summary>The span tag holding the outcome: <c>success</c> or a <see cref="BoardFieldsFallbacks"/> code.</summary>
    public const string OutcomeTag = "jobradar.board_fields.outcome";

    /// <summary>The span tag counting the confirmed criteria.</summary>
    public const string CriteriaTag = "jobradar.board_fields.criteria";

    /// <summary>The span tag counting the board fields added.</summary>
    public const string FieldsAddedTag = "jobradar.board_fields.fields_added";

    /// <summary>The span tag counting the answer entries ignored.</summary>
    public const string EntriesIgnoredTag = "jobradar.board_fields.entries_ignored";

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["fields"],
          "properties": {
            "fields": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["id", "name", "value", "covers_fully"],
                "properties": {
                  "id": { "type": "string" },
                  "name": { "type": "string" },
                  "value": { "type": "string" },
                  "covers_fully": { "type": "boolean" }
                }
              }
            }
          }
        }
        """;

    private static readonly string[] EntryProperties = ["id", "name", "value", "covers_fully"];

    /// <summary>The JSON schema the model must answer with, sent as the response format.</summary>
    public static ChatResponseFormat ResponseFormat { get; } = ChatResponseFormat.ForJsonSchema(
        JsonDocument.Parse(SchemaJson).RootElement.Clone(),
        "board_fields",
        "The board's search field for each confirmed criterion it fits.");

    /// <summary>The embedded prompt, from <c>Ingestion/Prompts/board-fields.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <summary>The board fields offered per kind; <see cref="SourceFilterParser.FieldsOf"/> unless a test sets it.</summary>
    internal Func<string, IReadOnlyList<string>> FieldLookup { get; init; } = SourceFilterParser.FieldsOf;

    /// <summary>Adds the fields of a board of <paramref name="boardKind"/> (a <c>KindName</c>) to <paramref name="confirmed"/>.</summary>
    public async Task<BoardFieldsResult> AddAsync(SourceCriteria confirmed, string boardKind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var result = await RunAsync(confirmed, boardKind, activity, cancellationToken).ConfigureAwait(false);
        activity?.SetTag(OutcomeTag, result.FallbackReason ?? "success");
        activity?.SetTag(CriteriaTag, confirmed.Criteria.Count);
        activity?.SetTag(FieldsAddedTag, result.FieldsAdded);
        activity?.SetTag(EntriesIgnoredTag, result.EntriesIgnored);
        return result;
    }

    private async Task<BoardFieldsResult> RunAsync(SourceCriteria confirmed, string boardKind, Activity? activity, CancellationToken cancellationToken)
    {
        if (confirmed.Criteria.Count == 0)
        {
            return Fallback(confirmed, BoardFieldsFallbacks.NoCriteria);
        }

        var fields = FieldLookup(boardKind);
        if (fields.Count == 0)
        {
            return Fallback(confirmed, BoardFieldsFallbacks.NoBoardFields);
        }

        string? answer;
        try
        {
            var prompt = await prompts.GetAsync(EmbeddedPrompts.BoardFields, cancellationToken).ConfigureAwait(false);
            prompt.SetTags(activity);
            var input = JsonSerializer.Serialize(new
            {
                criteria = confirmed.Criteria.Select(c => new
                {
                    id = c.Id,
                    kind = c.Kind.ToString(),
                    description = c.Description,
                    salary = c.Salary is { } s ? new { amount = s.Amount, currency = s.Currency, period = s.Period.ToString() } : null,
                }),
                board = boardKind,
                board_fields = fields,
            });
            ChatMessage[] messages = [new(ChatRole.System, prompt.Text), new(ChatRole.User, input)];
            var options = new ChatOptions { ResponseFormat = ResponseFormat }.WithProfileData();
            var response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            answer = response.Text;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Fallback(confirmed, exception switch
            {
                LlmNotConfiguredException => BoardFieldsFallbacks.NotConfigured,
                LlmInputTooLargeException => BoardFieldsFallbacks.InputTooLarge,
                _ => BoardFieldsFallbacks.RequestFailed,
            });
        }

        return Apply(confirmed, answer, fields);
    }

    private static BoardFieldsResult Apply(SourceCriteria confirmed, string? answer, IReadOnlyList<string> fields)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return Fallback(confirmed, BoardFieldsFallbacks.AnswerInvalid);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return Fallback(confirmed, BoardFieldsFallbacks.AnswerInvalid);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Fallback(confirmed, BoardFieldsFallbacks.AnswerInvalid);
            }

            var entries = Entries(document.RootElement);
            if (entries is null)
            {
                return Fallback(confirmed, BoardFieldsFallbacks.AnswerOutOfSchema);
            }

            var ids = confirmed.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var repeated = entries.GroupBy(e => e.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            var accepted = new Dictionary<string, BoardField>(StringComparer.Ordinal);
            var ignored = 0;
            foreach (var entry in entries)
            {
                var value = entry.Value.Trim();
                if (!ids.Contains(entry.Id) || repeated.Contains(entry.Id) || !fields.Contains(entry.Name, StringComparer.Ordinal) || value.Length == 0)
                {
                    ignored++;
                    continue;
                }

                accepted[entry.Id] = new BoardField(entry.Name, value, entry.CoversFully);
            }

            var criteria = new SourceCriteria(confirmed.Criteria.Select(c =>
                new SourceCriterion(c.Id, c.Kind, c.Description, c.Salary, accepted.GetValueOrDefault(c.Id))));
            return new BoardFieldsResult(criteria, null, accepted.Count, ignored);
        }
    }

    /// <summary>The answer's entries, or null when the answer breaks the schema.</summary>
    private static List<Entry>? Entries(JsonElement root)
    {
        var rootProperties = root.EnumerateObject().ToList();
        if (rootProperties.Count != 1 || rootProperties[0].Name != "fields" || rootProperties[0].Value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var entries = new List<Entry>();
        foreach (var item in rootProperties[0].Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!EntryProperties.Contains(property.Name, StringComparer.Ordinal) || !properties.TryAdd(property.Name, property.Value))
                {
                    return null;
                }
            }

            if (properties.Count != EntryProperties.Length
                || properties["id"].ValueKind != JsonValueKind.String
                || properties["name"].ValueKind != JsonValueKind.String
                || properties["value"].ValueKind != JsonValueKind.String
                || properties["covers_fully"].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            entries.Add(new Entry(
                properties["id"].GetString() ?? string.Empty,
                properties["name"].GetString() ?? string.Empty,
                properties["value"].GetString() ?? string.Empty,
                properties["covers_fully"].GetBoolean()));
        }

        return entries;
    }

    private static BoardFieldsResult Fallback(SourceCriteria confirmed, string reason) => new(
        new SourceCriteria(confirmed.Criteria.Select(c => new SourceCriterion(c.Id, c.Kind, c.Description, c.Salary))),
        reason,
        0,
        0);

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Ingestion.Prompts.board-fields.md";
        using var stream = typeof(BoardFieldsStep).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record Entry(string Id, string Name, string Value, bool CoversFully);
}
