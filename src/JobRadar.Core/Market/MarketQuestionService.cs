using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Market;

/// <summary>The chat clients of the four market-question steps, each with its own configured model.</summary>
public sealed record MarketStepClients(IChatClient Classify, IChatClient Filters, IChatClient Rerank, IChatClient Answer);

/// <summary>
/// Answers market questions as a Microsoft Agent Framework workflow (#129): classify (lookup or aggregate) → filters
/// (<see cref="OfferSearchFilters"/> as JSON) → evidence (lookups from <see cref="IHybridRetriever"/>, aggregates from the
/// typed <see cref="MarketAggregates"/>) → rerank (lookups only) → answer → <see cref="MarketCitationValidator"/>.
/// Only claims citing a retrieved offer URL or an SQL result id survive; aggregate numbers are rendered from the typed
/// SQL results with the invariant culture, never from model text. Too little evidence, or no surviving claim, gives
/// NotEnoughData. The owner's language (<see cref="AppSettingsStore"/>; none stored means Polish) is read once per
/// question, by the answer step, and sent to that step only as <c>language</c> ('pl' or 'en') so its claims are written
/// in it. Spans carry the step, prompt name/version/source, counts, status, error type and token and cost usage
/// (per model step, summed on the ask span); never question, prompt, model or offer text. The workflow's own telemetry is not enabled.
/// </summary>
public sealed class MarketQuestionService(
    IHybridRetriever retriever,
    MarketAggregates aggregates,
    AppSettingsStore settings,
    IPromptProvider prompts,
    MarketStepClients clients,
    IOptions<MarketOptions> options,
    TimeProvider timeProvider) : IMarketQuestionService
{
    /// <summary>The span of one market question.</summary>
    public const string SpanName = "market.ask";

    /// <summary>The span of one workflow step.</summary>
    public const string StepSpanName = "market.step";

    /// <summary>The lookup kind.</summary>
    public const string LookupKind = "lookup";

    /// <summary>The aggregate kind.</summary>
    public const string AggregateKind = "aggregate";

    private static readonly JsonSerializerOptions FilterJson = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new SalaryFloorJsonConverter() },
    };

    private static readonly JsonSerializerOptions RequestJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly MarketOptions _options = options.Value;

    /// <inheritdoc />
    public async Task<MarketAnswer> AskAsync(string question, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(question);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var usage = new UsageTotals();
        try
        {
            var answer = await RunWorkflowAsync(question, usage, cancellationToken).ConfigureAwait(false);
            usage.SetTags(activity);
            activity?.SetTag("jobradar.market.status", answer.Status.ToString());
            activity?.SetTag("jobradar.market.citation_count", answer.Citations.Count);
            activity?.SetTag("jobradar.market.sql_result_count", answer.SqlResults.Count);
            return answer;
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            usage.SetTags(activity);
            activity?.SetTag("error.type", exception.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
    }

    private async Task<MarketAnswer> RunWorkflowAsync(string question, UsageTotals usage, CancellationToken cancellationToken)
    {
        var workflow = BuildWorkflow(usage);
        await using var run = await InProcessExecution.RunAsync(workflow, new MarketRun(question), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        MarketAnswer? answer = null;
        foreach (var workflowEvent in run.OutgoingEvents)
        {
            switch (workflowEvent)
            {
                case WorkflowOutputEvent output when output.Is<MarketAnswer>(out var produced):
                    answer = produced;
                    break;
                case ExecutorFailedEvent { Data: Exception failure }:
                    throw failure;
                case WorkflowErrorEvent { Exception: { } error }:
                    throw error;
            }
        }

        return answer ?? NotEnoughData();
    }

    /// <summary>The not-enough-data answer: the fixed text, no citations and no SQL results.</summary>
    public static MarketAnswer NotEnoughData() =>
        new(MarketAnswerStatus.NotEnoughData, NotEnoughDataMarketQuestionService.NotEnoughDataText, [], []);

    private Workflow BuildWorkflow(UsageTotals usage)
    {
        var classify = ((Func<MarketRun, IWorkflowContext, CancellationToken, ValueTask<MarketRun>>)((r, _, ct) => ClassifyAsync(r, usage, ct))).BindAsExecutor("classify");
        var filters = ((Func<MarketRun, IWorkflowContext, CancellationToken, ValueTask<MarketRun>>)((r, _, ct) => FiltersAsync(r, usage, ct))).BindAsExecutor("filters");
        var evidence = ((Func<MarketRun, IWorkflowContext, CancellationToken, ValueTask<MarketRun>>)EvidenceAsync).BindAsExecutor("evidence");
        var rerank = ((Func<MarketRun, IWorkflowContext, CancellationToken, ValueTask<MarketRun>>)((r, _, ct) => RerankAsync(r, usage, ct))).BindAsExecutor("rerank");
        var answer = ((Func<MarketRun, IWorkflowContext, CancellationToken, ValueTask<MarketAnswer>>)((r, _, ct) => AnswerAsync(r, usage, ct))).BindAsExecutor("answer");
        var notEnough = ((Func<MarketRun, MarketAnswer>)(_ => NotEnoughData())).BindAsExecutor("not-enough-data");

        return new WorkflowBuilder(classify)
            .WithName("market-question")
            .AddEdge<MarketRun>(classify, filters, r => r is { Stopped: false })
            .AddEdge<MarketRun>(classify, notEnough, r => r is { Stopped: true })
            .AddEdge(filters, evidence)
            .AddEdge<MarketRun>(evidence, rerank, r => r is { Stopped: false, Kind: LookupKind })
            .AddEdge<MarketRun>(evidence, answer, r => r is { Stopped: false, Kind: AggregateKind })
            .AddEdge<MarketRun>(evidence, notEnough, r => r is { Stopped: true })
            .AddEdge(rerank, answer)
            .WithOutputFrom(answer, notEnough)
            .Build();
    }

    // ---- classify -------------------------------------------------------------------------------------------

    private async ValueTask<MarketRun> ClassifyAsync(MarketRun run, UsageTotals usage, CancellationToken cancellationToken)
    {
        var reply = await CallAsync(clients.Classify, usage, EmbeddedPrompts.MarketClassify, new { question = run.Question }, cancellationToken)
            .ConfigureAwait(false);
        var classification = ParseClassification(reply);
        Activity.Current?.SetTag("jobradar.market.kind", classification?.Kind ?? "invalid");
        return classification is null
            ? run with { Stopped = true }
            : run with { Kind = classification.Kind, Tool = classification.Tool, Skill = classification.Skill };
    }

    private static Classification? ParseClassification(string? reply)
    {
        using var document = ParseObject(reply);
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        var kind = ReadString(root, "kind");
        if (kind == LookupKind)
        {
            return new Classification(LookupKind, null, null);
        }

        if (kind != AggregateKind)
        {
            return null;
        }

        var tool = ReadString(root, "tool");
        var skill = ReadString(root, "skill");
        return tool switch
        {
            "count_offers" or "salary_percentiles" or "top_skills" => new Classification(AggregateKind, tool, null),
            "skill_trend" when !string.IsNullOrWhiteSpace(skill) => new Classification(AggregateKind, tool, skill.Trim()),
            _ => null,
        };
    }

    // ---- filters --------------------------------------------------------------------------------------------

    private async ValueTask<MarketRun> FiltersAsync(MarketRun run, UsageTotals usage, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var reply = await CallAsync(clients.Filters, usage, EmbeddedPrompts.MarketFilters,
            new { question = run.Question, today = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, cancellationToken)
            .ConfigureAwait(false);
        var filters = ParseFilters(reply);
        Activity.Current?.SetTag("jobradar.market.filters_valid", filters is not null);
        return run with { Filters = filters ?? new OfferSearchFilters() };
    }

    private static OfferSearchFilters? ParseFilters(string? reply)
    {
        var json = StripFences(reply);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OfferSearchFilters>(json, FilterJson);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // ---- evidence -------------------------------------------------------------------------------------------

    private async ValueTask<MarketRun> EvidenceAsync(MarketRun run, IWorkflowContext context, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(StepSpanName);
        activity?.SetTag("jobradar.market.step", "evidence");
        var filters = run.Filters ?? new OfferSearchFilters();
        if (run.Kind == LookupKind)
        {
            var candidates = await retriever.RetrieveAsync(run.Question, filters, cancellationToken: cancellationToken).ConfigureAwait(false);
            activity?.SetTag("jobradar.market.candidate_count", candidates.Count);
            return candidates.Count == 0 ? run with { Stopped = true } : run with { Offers = candidates };
        }

        var (table, sampleSize) = await AggregateAsync(run.Tool!, run.Skill, filters, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("jobradar.market.tool", run.Tool);
        activity?.SetTag("jobradar.market.sample_size", sampleSize);
        return sampleSize < _options.MinAggregateSampleSize ? run with { Stopped = true } : run with { SqlResults = [table] };
    }

    private async Task<(MarketSqlResult Table, int SampleSize)> AggregateAsync(
        string tool, string? skill, OfferSearchFilters filters, CancellationToken cancellationToken)
    {
        switch (tool)
        {
            case "count_offers":
                {
                    var result = await aggregates.CountOffersAsync(filters, cancellationToken).ConfigureAwait(false);
                    return (new MarketSqlResult("Matching offers", ["Offers"], [[Cell(result.Count)]]), result.SampleSize);
                }

            case "salary_percentiles":
                {
                    var result = await aggregates.SalaryPercentilesAsync(filters, cancellationToken).ConfigureAwait(false);
                    var rows = result.Groups.Select(g => (IReadOnlyList<string>)
                        [g.ContractType, g.Currency, g.Period.ToString(), Cell(g.P25), Cell(g.P50), Cell(g.P75), Cell(g.SampleSize)]).ToList();
                    return (new MarketSqlResult("Salary percentiles", ["Contract", "Currency", "Period", "P25", "Median", "P75", "Offers"], rows),
                        result.SampleSize);
                }

            case "top_skills":
                {
                    var result = await aggregates.TopSkillsAsync(filters, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var rows = result.Skills.Select(s => (IReadOnlyList<string>)[s.Name, Cell(s.Count), Cell(result.SampleSize)]).ToList();
                    return (new MarketSqlResult("Top skills", ["Skill", "Offers with skill", "Matching offers"], rows), result.SampleSize);
                }

            default:
                {
                    var result = await aggregates.SkillTrendAsync(skill!, filters, cancellationToken).ConfigureAwait(false);
                    var rows = result.Months.Select(m => (IReadOnlyList<string>)
                        [m.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture), Cell(m.Count), Cell(m.SampleSize)]).ToList();
                    return (new MarketSqlResult($"Skill trend: {skill}", ["Month", "Offers with skill", "Offers"], rows), result.SampleSize);
                }
        }
    }

    private static string Cell(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Cell(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);

    // ---- rerank ---------------------------------------------------------------------------------------------

    private async ValueTask<MarketRun> RerankAsync(MarketRun run, UsageTotals usage, CancellationToken cancellationToken)
    {
        var candidates = run.Offers;
        var reply = await CallAsync(clients.Rerank, usage, EmbeddedPrompts.MarketRerank, new
        {
            question = run.Question,
            offers = candidates.Select(o => new { id = o.OfferId, title = o.Title, company = o.Company, snippet = o.Snippet }),
        }, cancellationToken).ConfigureAwait(false);

        var byId = candidates.ToDictionary(o => o.OfferId);
        var ranked = ParseIds(reply).Where(byId.ContainsKey).Distinct().Select(id => byId[id]).ToList();
        Activity.Current?.SetTag("jobradar.market.rerank_valid", ranked.Count > 0);
        var kept = (ranked.Count > 0 ? ranked : candidates).Take(Math.Max(1, _options.RerankTopN)).ToList();
        return run with { Offers = kept };
    }

    private static List<long> ParseIds(string? reply)
    {
        using var document = ParseObject(reply);
        if (document is null || !document.RootElement.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var parsed = new List<long>();
        foreach (var id in ids.EnumerateArray())
        {
            if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number))
            {
                parsed.Add(number);
            }
            else if (id.ValueKind == JsonValueKind.String
                && long.TryParse(id.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text))
            {
                parsed.Add(text);
            }
        }

        return parsed;
    }

    // ---- answer and validation ------------------------------------------------------------------------------

    private async ValueTask<MarketAnswer> AnswerAsync(MarketRun run, UsageTotals usage, CancellationToken cancellationToken)
    {
        var sqlResults = run.SqlResults;
        var language = await settings.GetLanguageAsync(cancellationToken).ConfigureAwait(false) ?? AppLanguage.Pl;
        var reply = await CallAsync(clients.Answer, usage, EmbeddedPrompts.MarketAnswer, new
        {
            question = run.Question,
            language = AppSettingsStore.ToCode(language),
            offers = run.Offers.Select(o => new { url = o.Url, title = o.Title, company = o.Company, snippet = o.Snippet }),
            sqlResults = sqlResults.Select((t, i) => new { id = MarketCitationValidator.SqlId(i), title = t.Title, columns = t.Columns, rows = t.Rows }),
        }, cancellationToken).ConfigureAwait(false);

        var claims = ParseClaims(reply);
        var validation = MarketCitationValidator.Validate(claims, run.Offers.Select(o => o.Url).ToList(), sqlResults);
        Activity.Current?.SetTag("jobradar.market.claim_count", claims.Count);
        Activity.Current?.SetTag("jobradar.market.removed_count", validation.RemovedCount);
        if (validation.Kept.Count == 0)
        {
            return NotEnoughData();
        }

        var byUrl = run.Offers.GroupBy(o => o.Url, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var citations = validation.Kept
            .SelectMany(c => c.Citations)
            .Where(byUrl.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .Select(url => new MarketCitation(url, byUrl[url].Title))
            .ToList();
        var text = string.Join(" ", validation.Kept.Select(c => c.Text.Trim()));
        return new MarketAnswer(MarketAnswerStatus.Answered, text, citations, sqlResults);
    }

    private static List<MarketClaim> ParseClaims(string? reply)
    {
        using var document = ParseObject(reply);
        if (document is null || !document.RootElement.TryGetProperty("claims", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var claims = new List<MarketClaim>();
        foreach (var item in items.EnumerateArray())
        {
            var text = ReadString(item, "text");
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var citations = new List<string>();
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("citations", out var cited) && cited.ValueKind == JsonValueKind.Array)
            {
                citations.AddRange(cited.EnumerateArray()
                    .Where(c => c.ValueKind == JsonValueKind.String)
                    .Select(c => c.GetString())
                    .OfType<string>()
                    .Where(c => c.Length > 0));
            }

            claims.Add(new MarketClaim(text, citations));
        }

        return claims;
    }

    // ---- shared ---------------------------------------------------------------------------------------------

    /// <summary>One step's model call: the resolved prompt as the system message and the JSON input as the user message.</summary>
    private async Task<string?> CallAsync(IChatClient client, UsageTotals usage, string promptName, object input, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(StepSpanName);
        activity?.SetTag("jobradar.market.step", promptName);
        var prompt = await prompts.GetAsync(promptName, cancellationToken).ConfigureAwait(false);
        prompt.SetTags(activity);
        ChatMessage[] messages = [new(ChatRole.System, prompt.Text), new(ChatRole.User, JsonSerializer.Serialize(input, RequestJson))];
        var response = await client.GetResponseAsync(messages, new ChatOptions { ResponseFormat = ChatResponseFormat.Json }, cancellationToken)
            .ConfigureAwait(false);
        var step = new UsageTotals();
        step.Add(response);
        step.SetTags(activity);
        usage.Add(response);
        return response.Text;
    }

    private static JsonDocument? ParseObject(string? reply)
    {
        var json = StripFences(reply);
        if (json is null)
        {
            return null;
        }

        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The reply without surrounding whitespace or a Markdown code fence, or null when it is empty.</summary>
    private static string? StripFences(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        var text = reply.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = text.IndexOf('\n', StringComparison.Ordinal);
            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstLine > 0 && lastFence > firstLine)
            {
                text = text[(firstLine + 1)..lastFence].Trim();
            }
        }

        return text;
    }

    private static string? ReadString(JsonElement item, string name)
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
            return null;
        }
    }

    private sealed record Classification(string Kind, string? Tool, string? Skill);

    /// <summary>
    /// The token counts and cost (USD) the model calls reported, summed; only the counts that some call reported are
    /// set as <c>gen_ai.usage.*</c> tags. Numbers only, never content.
    /// </summary>
    private sealed class UsageTotals
    {
        private readonly Lock _gate = new();
        private long? _input;
        private long? _output;
        private double? _cost;

        public void Add(ChatResponse response)
        {
            var cost = response.AdditionalProperties?.TryGetValue(LlmUsage.CostKey, out var value) == true ? value switch
            {
                double d => d,
                float f => f,
                decimal m => (double)m,
                _ => (double?)null,
            } : null;
            lock (_gate)
            {
                _input = Sum(_input, response.Usage?.InputTokenCount);
                _output = Sum(_output, response.Usage?.OutputTokenCount);
                _cost = cost is { } c ? (_cost ?? 0) + c : _cost;
            }
        }

        public void SetTags(Activity? activity)
        {
            if (activity is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_input is { } input)
                {
                    activity.SetTag("gen_ai.usage.input_tokens", input);
                }

                if (_output is { } output)
                {
                    activity.SetTag("gen_ai.usage.output_tokens", output);
                }

                if (_cost is { } cost)
                {
                    activity.SetTag("gen_ai.usage.cost", cost);
                }
            }
        }

        private static long? Sum(long? total, long? add) => add is { } a ? (total ?? 0) + a : total;
    }

    /// <summary>The state passed between the workflow's executors.</summary>
    internal sealed record MarketRun(string Question)
    {
        public bool Stopped { get; init; }

        public string? Kind { get; init; }

        public string? Tool { get; init; }

        public string? Skill { get; init; }

        [JsonIgnore]
        public OfferSearchFilters? Filters { get; init; }

        public IReadOnlyList<RetrievedOffer> Offers { get; init; } = [];

        public IReadOnlyList<MarketSqlResult> SqlResults { get; init; } = [];
    }
}
