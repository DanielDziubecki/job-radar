using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Ranking;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Cv;

/// <summary>A selected CV line with its source id, heading and verbatim evidence.</summary>
public sealed record TailoredStatement(string BlockId, string? Heading, string Text, string Evidence);

/// <summary>The selected statements or a fixed failure reason, with removal counts and the reported cost.</summary>
public sealed record TailoringResult(
    string? FailureReason, IReadOnlyList<TailoredStatement> Statements, IReadOnlyDictionary<string, int> RemovedCounts, decimal? CostUsd)
{
    /// <summary>Whether any verified statements were kept.</summary>
    public bool Succeeded => FailureReason is null && Statements.Count > 0;
}

/// <summary>
/// Tailors a CV by selecting verified source blocks. With <paramref name="redaction"/>, the model's reply text is added to
/// the telemetry redaction before it is validated, as a backup to the content-free spans and logs.
/// </summary>
public sealed class CvTailor(PrivateDataGuard guard, ProfileRedactionState? redaction = null)
{
    /// <summary>The name of the span of one CV tailoring run.</summary>
    public const string SpanName = "cv.tailor";

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["blocks"],
          "properties": {
            "blocks": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["block_id", "quote"],
                "properties": {
                  "block_id": { "type": "string" },
                  "quote": { "type": "string" }
                }
              }
            }
          }
        }
        """;

    private static readonly ChatResponseFormat SelectionFormat = ChatResponseFormat.ForJsonSchema(
        JsonSerializer.Deserialize<JsonElement>(SchemaJson), "cv_tailoring", "Ordered CV block ids and their full quotes.");

    /// <summary>The tailoring system prompt, embedded from <c>Cv/Prompts/tailoring.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <summary>Tailors one CV for one offer with a single model response.</summary>
    public async Task<TailoringResult> TailorAsync(
        IChatClient client, PromptResolution prompt, string cvText, Offer offer, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        prompt.SetTags(activity);
        guard.EnsureOpen();
        var blocks = SourceBlocks(cvText);
        activity?.SetTag("jobradar.cv.block_count", blocks.Count);
        var input = JsonSerializer.Serialize(new
        {
            offer = new
            {
                title = offer.Title,
                company = offer.Company,
                seniority = offer.Seniority,
                required_skills = offer.RequiredSkills,
                nice_to_have_skills = offer.NiceToHaveSkills,
            },
            blocks = blocks.Select(block => new { block_id = block.Id, heading = block.Heading, text = block.Text }),
        });
        ChatMessage[] messages = [new(ChatRole.System, prompt.Text), new(ChatRole.User, input)];
        var options = new ChatOptions { ResponseFormat = SelectionFormat }.WithProfileData();
        var response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        redaction?.Add(response.Text);
        var result = Validate(response.Text, blocks, RankingJob.ReportedCost(response));
        activity?.SetTag("jobradar.cv.kept_count", result.Statements.Count);
        activity?.SetTag("jobradar.cv.removed_count", result.RemovedCounts.Values.Sum());
        activity?.SetTag("jobradar.cv.outcome", result.FailureReason ?? "succeeded");
        return result;
    }

    private static List<SourceBlock> SourceBlocks(string cvText)
    {
        var blocks = new List<SourceBlock>();
        string? heading = null;
        using var reader = new StringReader(cvText);
        while (reader.ReadLine() is { } line)
        {
            var text = line.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var id = "b" + (blocks.Count + 1).ToString(CultureInfo.InvariantCulture);
            blocks.Add(new SourceBlock(id, heading, text));
            if (text.Length <= 80 && text[^1] is not ('.' or '!' or '?' or ':'))
            {
                heading = text;
            }
        }

        return blocks;
    }

    private static TailoringResult Validate(string? answer, List<SourceBlock> blocks, decimal? cost)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return Failed("answer_empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return Failed("answer_not_json");
        }

        using (document)
        {
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("blocks"u8, out var picks)
                && picks.ValueKind == JsonValueKind.Array
                ? ValidatePicks(picks, blocks, cost)
                : Failed("answer_invalid_shape");
        }

        TailoringResult Failed(string reason) => new(reason, [], new Dictionary<string, int>(), cost);
    }

    private static TailoringResult ValidatePicks(JsonElement picks, List<SourceBlock> blocks, decimal? cost)
    {
        var statements = new List<TailoredStatement>();
        var removed = new Dictionary<string, int>(StringComparer.Ordinal);
        var byId = blocks.ToDictionary(block => block.Id, StringComparer.Ordinal);
        var keptIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pick in picks.EnumerateArray())
        {
            var id = ReadString(pick, "block_id"u8);
            if (id is null || !byId.TryGetValue(id, out var block))
            {
                Remove("unknown_block");
                continue;
            }

            var quote = ReadString(pick, "quote"u8);
            if (quote is null || !string.Equals(NormalizeWhitespace(quote), NormalizeWhitespace(block.Text), StringComparison.Ordinal))
            {
                Remove("quote_mismatch");
                continue;
            }

            if (!keptIds.Add(id))
            {
                Remove("duplicate");
                continue;
            }

            statements.Add(new TailoredStatement(block.Id, block.Heading, block.Text, block.Text));
        }

        return new TailoringResult(statements.Count == 0 ? "no_valid_blocks" : null, statements, removed, cost);

        void Remove(string reason) => removed[reason] = removed.GetValueOrDefault(reason) + 1;
    }

    private static string? ReadString(JsonElement item, ReadOnlySpan<byte> name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            // JSON may contain string escapes that cannot be decoded (e.g. an unpaired surrogate).
            return null;
        }
    }

    private static string NormalizeWhitespace(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Cv.Prompts.tailoring.md";
        using var stream = typeof(CvTailor).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record SourceBlock(string Id, string? Heading, string Text);
}
